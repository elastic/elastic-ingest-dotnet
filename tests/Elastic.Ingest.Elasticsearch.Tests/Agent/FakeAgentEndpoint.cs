// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Ingest.Elasticsearch.Tests.Agent;

/// <summary>What the endpoint received.</summary>
public sealed record AgentRequest(string Method, string PathAndQuery, IReadOnlyDictionary<string, string> Headers, byte[] Body);

/// <summary>
/// A listener that answers like the HTTP endpoint input of Filebeat 9.5 does, which was checked against a running Filebeat: a script decides each answer,
/// and the requests it saw are kept.
/// </summary>
public sealed class FakeAgentEndpoint : IDisposable
{
	private readonly HttpListener _listener;
	private readonly CancellationTokenSource _stop = new();
	private readonly Task _loop;
	private readonly Func<AgentRequest, int, (int Status, string Body)> _respond;
	private int _count;

	private readonly Func<int, IReadOnlyDictionary<string, string>?>? _responseHeaders;

	/// <param name="respond">Decides each answer.</param>
	/// <param name="responseHeaders">Headers of each answer.</param>
	/// <param name="pickPort">Gives the port to try. A free port is found by binding and closing a socket, and something else can take it before the listener binds it, so the listener is started again on another one.</param>
	public FakeAgentEndpoint(
		Func<AgentRequest, int, (int Status, string Body)>? respond = null,
		Func<int, IReadOnlyDictionary<string, string>?>? responseHeaders = null,
		Func<int>? pickPort = null
	)
	{
		_responseHeaders = responseHeaders;
		_respond = respond ?? ((_, _) => (200, "{\"message\": \"success\"}"));
		pickPort ??= FreePort;
		for (var attempt = 1; ; attempt++)
		{
			// a listener that failed to start is disposed, so every attempt has its own
			var port = pickPort();
			var listener = new HttpListener();
			listener.Prefixes.Add($"http://localhost:{port}/");
			try
			{
				listener.Start();
				_listener = listener;
				Port = port;
				break;
			}
			catch (HttpListenerException) when (attempt < 10)
			{
				// the port was taken between finding it and binding it
			}
		}
		Uri = new Uri($"http://localhost:{Port}");
		_loop = Task.Run(Loop);
	}

	public int Port { get; }
	public Uri Uri { get; }
	public ConcurrentQueue<AgentRequest> Requests { get; } = new();

	private static int FreePort()
	{
		var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
		l.Start();
		var port = ((IPEndPoint)l.LocalEndpoint).Port;
		l.Stop();
		return port;
	}

	private async Task Loop()
	{
		while (!_stop.IsCancellationRequested)
		{
			HttpListenerContext ctx;
			try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
			catch { return; }

			using var ms = new MemoryStream();
			await ctx.Request.InputStream.CopyToAsync(ms).ConfigureAwait(false);
			var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (string? key in ctx.Request.Headers.AllKeys)
			{
				if (key != null)
					headers[key] = ctx.Request.Headers[key]!;
			}
			var request = new AgentRequest(ctx.Request.HttpMethod, ctx.Request.Url!.PathAndQuery, headers, ms.ToArray());
			var count = Interlocked.Increment(ref _count);
			var (status, body) = _respond(request, count);
			if (_responseHeaders?.Invoke(count) is { } extra)
				foreach (var kv in extra)
					ctx.Response.Headers[kv.Key] = kv.Value;
			Requests.Enqueue(request);
			ctx.Response.StatusCode = status;
			ctx.Response.ContentType = "application/json";
			var bytes = System.Text.Encoding.UTF8.GetBytes(body);
			await ctx.Response.OutputStream.WriteAsync(bytes.AsMemory()).ConfigureAwait(false);
			ctx.Response.Close();
		}
	}

	public void Dispose()
	{
		_stop.Cancel();
		_listener.Close();
		try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* closing the listener ends the loop */ }
	}
}
