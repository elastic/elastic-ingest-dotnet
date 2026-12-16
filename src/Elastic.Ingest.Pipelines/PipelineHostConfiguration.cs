// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Elastic.Channels.DiskSpooling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elastic.Ingest.Pipelines;

/// <summary>
/// Reads <see cref="PipelineHostOptions"/> from configuration, strictly: a key that is not an option, or a value that is not of the type of its option, is an
/// error, and every error is reported at once, with the path of the key. The standard binder ignores a misspelled key, and for limits that is the difference
/// between a budget that is applied and one that silently is not.
/// </summary>
public static class PipelineHostConfiguration
{
	/// <summary>Reads the options of a host from <paramref name="section"/>. Keys that are not there keep the default of their option.</summary>
	/// <remarks>When <c>Classes</c> is there, the classes in it are the classes of the host: the default ones are not added to them.</remarks>
	/// <exception cref="InvalidOperationException">A key is unknown or a value is not valid: all of them are in the message.</exception>
	public static PipelineHostOptions Read(IConfiguration section)
	{
		var errors = new List<string>();
		var options = new PipelineHostOptions();
		var reader = new Reader(section, SectionPath(section), errors);
		options.ExportSlots = reader.Int("ExportSlots", options.ExportSlots);
		options.ProcessSlots = reader.Int("ProcessSlots", options.ProcessSlots);
		options.DiskMaxBytes = reader.Long("DiskMaxBytes", options.DiskMaxBytes);
		options.SegmentBytes = reader.Long("SegmentBytes", options.SegmentBytes);
		options.SpoolDirectory = reader.String("SpoolDirectory", options.SpoolDirectory);
		options.MemoryMaxBytes = reader.Long("MemoryMaxBytes", options.MemoryMaxBytes);
		if (reader.Child("Classes") is { } classes)
		{
			options.Classes = new Dictionary<string, PriorityClassOptions>(StringComparer.OrdinalIgnoreCase);
			var classReader = new Reader(classes, reader.PathOf("Classes"), errors);
			foreach (var name in classReader.Names())
				if (classReader.Child(name) is { } one)
					options.Classes[name] = ReadClass(one, classReader.PathOf(name), errors);
			classReader.Done(allowAnyKey: true);
		}
		reader.Done();
		if (errors.Count > 0)
			throw new InvalidOperationException(
				"The pipeline host configuration is not valid:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => " - " + e))
			);
		return options;
	}

	private static PriorityClassOptions ReadClass(IConfiguration section, string path, List<string> errors)
	{
		var options = new PriorityClassOptions();
		var reader = new Reader(section, path, errors);
		options.ExportGuaranteePerChannel = reader.Int("ExportGuaranteePerChannel", options.ExportGuaranteePerChannel);
		options.ProcessGuaranteePerChannel = reader.Int("ProcessGuaranteePerChannel", options.ProcessGuaranteePerChannel);
		options.MaxConcurrency = reader.Int("MaxConcurrency", options.MaxConcurrency);
		options.Priority = reader.Int("Priority", options.Priority);
		options.SpoolMaxBytes = reader.Long("SpoolMaxBytes", options.SpoolMaxBytes);
		options.SpoolGuaranteeSegments = reader.Int("SpoolGuaranteeSegments", options.SpoolGuaranteeSegments);
		options.SpoolWeight = reader.Int("SpoolWeight", options.SpoolWeight);
		options.SpoolFullMode = reader.Enum("SpoolFullMode", options.SpoolFullMode);
		options.MaxCpuCores = reader.Double("MaxCpuCores", options.MaxCpuCores);
		options.CpuBurst = reader.TimeSpan("CpuBurst", options.CpuBurst);
		options.MemoryGuaranteePerPipelineBytes = reader.Long("MemoryGuaranteePerPipelineBytes", options.MemoryGuaranteePerPipelineBytes);
		options.MemoryWeight = reader.Int("MemoryWeight", options.MemoryWeight);
		reader.Done();
		return options;
	}

	private static string SectionPath(IConfiguration section) => section is IConfigurationSection s && !string.IsNullOrEmpty(s.Path) ? s.Path : "(root)";

	private sealed class Reader
	{
		private readonly Dictionary<string, IConfigurationSection> _children = new(StringComparer.OrdinalIgnoreCase);
		private readonly HashSet<string> _read = new(StringComparer.OrdinalIgnoreCase);
		private readonly string _path;
		private readonly List<string> _errors;

		public Reader(IConfiguration section, string path, List<string> errors)
		{
			_path = path;
			_errors = errors;
			foreach (var child in section.GetChildren())
				_children[child.Key] = child;
		}

		public string PathOf(string key) => _path == "(root)" ? key : _path + ":" + key;

		public IEnumerable<string> Names() => _children.Keys.ToArray();

		public IConfigurationSection? Child(string key)
		{
			_ = _read.Add(key);
			return _children.TryGetValue(key, out var child) ? child : null;
		}

		public string String(string key, string fallback) => Scalar(key, fallback, static v => (true, v));

		public int Int(string key, int fallback) =>
			Scalar(key, fallback, static v => (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r), r), "a whole number");

		public long Long(string key, long fallback) =>
			Scalar(key, fallback, static v => (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r), r), "a whole number");

		public double Double(string key, double fallback) =>
			Scalar(key, fallback, static v => (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var r), r), "a number");

		public TimeSpan TimeSpan(string key, TimeSpan fallback) =>
			Scalar(key, fallback, static v => (System.TimeSpan.TryParse(v, CultureInfo.InvariantCulture, out var r), r), "a time span such as 00:00:01");

#pragma warning disable CA2263 // the generic Enum.IsDefined and GetNames do not exist on the netstandard targets
		public T Enum<T>(string key, T fallback) where T : struct, Enum =>
			Scalar(
				key,
				fallback,
				static v => (System.Enum.TryParse<T>(v, true, out var r) && System.Enum.IsDefined(typeof(T), r), r),
				"one of " + string.Join(", ", System.Enum.GetNames(typeof(T)))
			);
#pragma warning restore CA2263

		private T Scalar<T>(string key, T fallback, Func<string, (bool Ok, T Value)> parse, string expected = "a text")
		{
			_ = _read.Add(key);
			if (!_children.TryGetValue(key, out var child))
				return fallback;
			if (child.Value is null)
			{
				_errors.Add($"'{PathOf(key)}' is a section, and it must be {expected}.");
				return fallback;
			}
			var (ok, value) = parse(child.Value);
			if (ok)
				return value;
			_errors.Add($"'{PathOf(key)}' is '{child.Value}', and it must be {expected}.");
			return fallback;
		}

		/// <summary>Reports the keys nothing read.</summary>
		public void Done(bool allowAnyKey = false)
		{
			if (allowAnyKey)
				return;
			foreach (var key in _children.Keys.Where(k => !_read.Contains(k)))
				_errors.Add(
					$"'{PathOf(key)}' is not an option. The options here are: {string.Join(", ", _read.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))}."
				);
		}
	}
}

/// <summary>Registers a <see cref="PipelineHost"/> in a service collection.</summary>
public static class PipelineHostServiceCollectionExtensions
{
	/// <summary>
	/// Adds a <see cref="PipelineHost"/> whose options are read strictly from <paramref name="configuration"/> (see <see cref="PipelineHostConfiguration"/>) when the
	/// host is first asked for, and runs it as a hosted service. The <see cref="TimeProvider"/> in the service collection is its clock, the system one if there is none.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The section with the options of the host.</param>
	/// <param name="declare">Declares the pipelines and their outputs, with the services to build them from.</param>
	public static IServiceCollection AddPipelineHost(
		this IServiceCollection services,
		IConfiguration configuration,
		Action<PipelineHostBuilder, IServiceProvider> declare
	)
	{
		_ = services.AddSingleton(sp =>
		{
			var builder = new PipelineHostBuilder(PipelineHostConfiguration.Read(configuration), sp.GetService<TimeProvider>());
			declare(builder, sp);
			return builder.Build();
		});
		_ = services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<PipelineHost>());
		return services;
	}
}
