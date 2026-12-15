// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Elastic.Ingest.Elasticsearch.IntegrationTests.Agent;

/// <summary>
/// A Filebeat in a container, with the <c>http_endpoint</c> input that Elastic Agent runs for the Custom HTTP Endpoint Logs integration, and a file output the
/// tests read back. It uses the <c>docker</c> command: there is nothing else to install, and no run without Docker.
/// </summary>
public sealed class FilebeatContainer : IAsyncDisposable
{
	/// <summary>The image. Set <c>FILEBEAT_IMAGE</c> to try another version.</summary>
	public static readonly string Image = Environment.GetEnvironmentVariable("FILEBEAT_IMAGE") ?? "docker.elastic.co/beats/filebeat:9.5.7";

	public const string HmacKey = "k3y";
	public const string Secret = "s3cret";

	// two inputs: one checks a shared secret in a header, the other an HMAC signature of the body
	private const string Config = """
		filebeat.inputs:
		  - type: http_endpoint
		    listen_address: 0.0.0.0
		    listen_port: 8081
		    url: "/secret"
		    secret.header: "X-Secret"
		    secret.value: "s3cret"
		  - type: http_endpoint
		    listen_address: 0.0.0.0
		    listen_port: 8082
		    url: "/signed"
		    hmac.header: "X-Sig"
		    hmac.key: "k3y"
		    hmac.type: sha256
		    hmac.prefix: "sha256="
		# publish at once: the default queue waits up to 10 seconds to fill a batch before it flushes, and an answer with wait_for_completion_timeout waits for that
		queue.mem:
		  events: 4096
		  flush.min_events: 1
		  flush.timeout: 100ms
		output.file:
		  path: /out
		  filename: events
		  rotate_every_kb: 100000
		logging.level: warning
		""";

	private readonly string _directory;
	private readonly string _name = "filebeat-" + Guid.NewGuid().ToString("N")[..8];

	private FilebeatContainer(string directory) => _directory = directory;

	public Uri SecretEndpoint { get; private set; } = null!;
	public Uri SignedEndpoint { get; private set; } = null!;

	/// <summary>Whether <c>docker</c> answers.</summary>
	public static async Task<bool> DockerAvailableAsync()
	{
		try
		{
			var (code, _) = await RunAsync("info --format {{.ServerVersion}}").ConfigureAwait(false);
			return code == 0;
		}
		catch (System.ComponentModel.Win32Exception)
		{
			return false;
		}
	}

	public static async Task<FilebeatContainer> StartAsync()
	{
		var directory = Directory.CreateTempSubdirectory("filebeat-test-").FullName;
		var container = new FilebeatContainer(directory);
		var output = Directory.CreateDirectory(Path.Combine(directory, "out")).FullName;
		await File.WriteAllTextAsync(Path.Combine(directory, "filebeat.yml"), Config).ConfigureAwait(false);
		// the container runs as another user than the one that made these
		if (!OperatingSystem.IsWindows())
		{
			File.SetUnixFileMode(output, (UnixFileMode)0b111_111_111);
			File.SetUnixFileMode(Path.Combine(directory, "filebeat.yml"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
		}

		var (code, text) = await RunAsync(
			$"run -d --name {container._name} -p 127.0.0.1::8081 -p 127.0.0.1::8082 " +
			$"-v \"{Path.Combine(directory, "filebeat.yml")}:/usr/share/filebeat/filebeat.yml:ro\" -v \"{output}:/out\" {Image} filebeat -e --strict.perms=false"
		).ConfigureAwait(false);
		if (code != 0)
			throw new InvalidOperationException($"docker run failed: {text}");

		container.SecretEndpoint = new Uri($"http://127.0.0.1:{await container.PortAsync(8081).ConfigureAwait(false)}");
		container.SignedEndpoint = new Uri($"http://127.0.0.1:{await container.PortAsync(8082).ConfigureAwait(false)}");
		await container.WaitUntilListeningAsync().ConfigureAwait(false);
		return container;
	}

	private async Task<int> PortAsync(int containerPort)
	{
		var (_, text) = await RunAsync($"port {_name} {containerPort}/tcp").ConfigureAwait(false);
		return int.Parse(text.Trim().Split('\n')[0].Split(':')[^1], CultureInfo.InvariantCulture);
	}

	private async Task WaitUntilListeningAsync()
	{
		using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
		var deadline = DateTime.UtcNow.AddMinutes(2);
		while (DateTime.UtcNow < deadline)
		{
			try
			{
				// a request without the secret is answered 401 once the input listens
				using var response = await http.PostAsync(new Uri(SecretEndpoint, "/secret"), new StringContent("[]")).ConfigureAwait(false);
				return;
			}
			catch (HttpRequestException)
			{
				await Task.Delay(500).ConfigureAwait(false);
			}
			catch (TaskCanceledException)
			{
				await Task.Delay(500).ConfigureAwait(false);
			}
		}
		var (_, logs) = await RunAsync($"logs {_name}").ConfigureAwait(false);
		throw new TimeoutException($"Filebeat did not listen in time. Its log:\n{logs}");
	}

	/// <summary>The documents Filebeat wrote to its output, as the <c>json</c> object of each event.</summary>
	public async Task<IReadOnlyList<JsonElement>> EventsAsync(int expected, TimeSpan wait)
	{
		var deadline = DateTime.UtcNow + wait;
		List<JsonElement> events;
		do
		{
			events = ReadEvents();
			if (events.Count >= expected)
				break;
			await Task.Delay(250).ConfigureAwait(false);
		} while (DateTime.UtcNow < deadline);
		return events;
	}

	public List<JsonElement> ReadEvents()
	{
		var result = new List<JsonElement>();
		foreach (var file in Directory.GetFiles(Path.Combine(_directory, "out"), "events*"))
		{
			using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using var reader = new StreamReader(stream, Encoding.UTF8);
			string? line;
			while ((line = reader.ReadLine()) != null)
			{
				if (line.Length == 0)
					continue;
				using var doc = JsonDocument.Parse(line);
				if (doc.RootElement.TryGetProperty("json", out var json))
					result.Add(json.Clone());
			}
		}
		return result;
	}

	private static async Task<(int Code, string Output)> RunAsync(string arguments)
	{
		var info = new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
		using var process = Process.Start(info)!;
		var stdout = process.StandardOutput.ReadToEndAsync();
		var stderr = process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync().ConfigureAwait(false);
		return (process.ExitCode, (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false)));
	}

	public async ValueTask DisposeAsync()
	{
		_ = await RunAsync($"rm -f {_name}").ConfigureAwait(false);
		try
		{
			Directory.Delete(_directory, true);
		}
		catch (IOException)
		{
			// the output was written by another user: it is in the temp folder anyway
		}
		catch (UnauthorizedAccessException)
		{
		}
	}
}
