// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;

namespace Elastic.Ingest.Pipelines;

/// <summary>
/// What a priority class gives the channels and spools that belong to it: a guarantee in each shared budget, a weight for the borrowed capacity, and a cap.
/// A pipeline names its class, and its channels take their defaults from it.
/// </summary>
public sealed class PriorityClassOptions
{
	/// <summary>Export slots kept free for each output channel of the class, in the shared export limiter.</summary>
	public int ExportGuaranteePerChannel { get; set; } = 1;

	/// <summary>Processing slots kept free for each input channel of the class, in the shared processing limiter.</summary>
	public int ProcessGuaranteePerChannel { get; set; } = 1;

	/// <summary>The most concurrent exports or processed batches one channel of the class may be given.</summary>
	public int MaxConcurrency { get; set; } = 8;

	/// <summary>
	/// Who is stopped first and who is last: the higher the number, the earlier a class is drained when the host stops, so that when the stop is cut short
	/// what is left unflushed is the lowest class's.
	/// </summary>
	public int Priority { get; set; }

	/// <summary>
	/// The most a spool of the class may take on disk. It is a ceiling, not a share: the spools of a host share <see cref="PipelineHostOptions.DiskMaxBytes"/>,
	/// and a spool takes a segment of it only when one is free or inside its guarantee (<see cref="SpoolGuaranteeSegments"/>). The ceilings may add up to more
	/// than the disk, that is the point of sharing it.
	/// </summary>
	public long SpoolMaxBytes { get; set; } = 256L * 1024 * 1024;

	/// <summary>
	/// The segments of the disk budget kept free for each spool of the class while it holds fewer. At least three: two to write and read, and room for the
	/// dead letters. The guarantees of all spools together must fit the disk.
	/// </summary>
	public int SpoolGuaranteeSegments { get; set; } = 3;

	/// <summary>The share of the segments nobody is guaranteed, relative to the spools of other classes, that each spool of the class may borrow. At least 1.</summary>
	public int SpoolWeight { get; set; } = 1;

	/// <summary>What a spool of the class does when it is full: wait, drop the batch that does not fit, or drop its oldest unread segments.</summary>
	public Channels.DiskSpooling.SpoolFullMode SpoolFullMode { get; set; } = Channels.DiskSpooling.SpoolFullMode.Wait;

	/// <summary>
	/// The processing time the pipelines of the class may use between them, in cores: 0.5 is half a second of processors' time a second. Zero, the default, is no
	/// limit. A batch is debited the time its processor took and the next one waits when the class is in debt, see <see cref="CpuBurst"/>. The limit is
	/// cooperative, it is the time spent in processors and not the CPU of a thread.
	/// </summary>
	public double MaxCpuCores { get; set; }

	/// <summary>How much unused processing time a class may save for a burst, as a time at the rate of <see cref="MaxCpuCores"/>. Defaults to one second.</summary>
	public TimeSpan CpuBurst { get; set; } = TimeSpan.FromSeconds(1);

	/// <summary>The bytes of the memory budget each pipeline of the class is guaranteed, whatever the other classes use. Only with <see cref="PipelineHostOptions.MemoryMaxBytes"/>.</summary>
	public long MemoryGuaranteePerPipelineBytes { get; set; }

	/// <summary>How the memory the classes borrow is shared: a class gets it in proportion to its weight.</summary>
	public int MemoryWeight { get; set; } = 1;
}

/// <summary>The limits of a host: the totals of the shared budgets, and the priority classes that split them.</summary>
public sealed class PipelineHostOptions
{
	/// <summary>Exports that run at once across all output channels.</summary>
	public int ExportSlots { get; set; } = 16;

	/// <summary>Batches that are processed at once across all input channels.</summary>
	public int ProcessSlots { get; set; } = 8;

	/// <summary>The most the spools of the host take on disk, together.</summary>
	public long DiskMaxBytes { get; set; } = 1024L * 1024 * 1024;

	/// <summary>The size of a segment of every spool.</summary>
	public long SegmentBytes { get; set; } = 16L * 1024 * 1024;

	/// <summary>
	/// The memory the input channels may hold between them, in bytes of the estimate each pipeline gives for an event. Zero, the default, is no memory budget.
	/// With a budget, every pipeline must say how big its events are, see <see cref="PipelineBuilder{TIn,TOut}.MeasuredBy"/>.
	/// </summary>
	public long MemoryMaxBytes { get; set; }

	/// <summary>The directory the spools live in, one directory per pipeline and output.</summary>
	public string SpoolDirectory { get; set; } = "spool";

	/// <summary>The classes by name.</summary>
	public Dictionary<string, PriorityClassOptions> Classes { get; set; } = new(StringComparer.OrdinalIgnoreCase)
	{
		["critical"] = new()
		{
			ExportGuaranteePerChannel = 4,
			ProcessGuaranteePerChannel = 2,
			MaxConcurrency = 8,
			Priority = 2,
			SpoolMaxBytes = 512L * 1024 * 1024
		},
		["normal"] = new()
		{
			ExportGuaranteePerChannel = 2,
			ProcessGuaranteePerChannel = 1,
			MaxConcurrency = 4,
			Priority = 1,
			SpoolMaxBytes = 256L * 1024 * 1024
		},
		["bulk"] = new()
		{
			ExportGuaranteePerChannel = 1,
			ProcessGuaranteePerChannel = 1,
			MaxConcurrency = 2,
			Priority = 0,
			SpoolMaxBytes = 128L * 1024 * 1024
		}
	};

}

/// <summary>What a channel of the host is, for the checks that run before anything is created.</summary>
public readonly struct ChannelPlan(string name, string @class, ChannelRole role, int concurrency)
{
	/// <summary>For the message.</summary>
	public string Name { get; } = name;

	/// <summary>The priority class.</summary>
	public string Class { get; } = @class;

	/// <summary>What the channel is for.</summary>
	public ChannelRole Role { get; } = role;

	/// <summary>The concurrency it will be given.</summary>
	public int Concurrency { get; } = concurrency;
}

/// <summary>What a planned channel does in the host.</summary>
public enum ChannelRole
{
	/// <summary>An input channel: it processes batches.</summary>
	Process,

	/// <summary>An output channel: it exports batches.</summary>
	Export,

	/// <summary>A spool in front of an output channel.</summary>
	Spool,

	/// <summary>An input channel that is charged to the memory budget.</summary>
	Memory
}

/// <summary>The checks of a host's configuration. They run when the host is built, report every broken rule at once, and never wait for the first write.</summary>
public static class PipelineHostGuards
{
	/// <summary>Every rule a configuration breaks. Empty when it is sound.</summary>
	public static IReadOnlyList<string> Check(PipelineHostOptions options, IReadOnlyCollection<ChannelPlan> channels)
	{
		List<string> errors = [];
		if (options.ExportSlots < 1)
			errors.Add("ExportSlots must be at least 1.");
		if (options.ProcessSlots < 1)
			errors.Add("ProcessSlots must be at least 1.");
		if (options.SegmentBytes < 1024)
			errors.Add("SegmentBytes must be at least 1024.");

		foreach (var entry in options.Classes)
		{
			var name = entry.Key;
			var cls = entry.Value;
			if (cls.MaxConcurrency < 1)
				errors.Add($"Class '{name}': MaxConcurrency must be at least 1.");
			if (cls.MaxCpuCores < 0)
				errors.Add($"Class '{name}': MaxCpuCores cannot be negative.");
			if (cls.MaxCpuCores > 0 && cls.CpuBurst <= TimeSpan.Zero)
				errors.Add($"Class '{name}': CpuBurst must be positive when MaxCpuCores is set.");
			if (cls.MemoryWeight < 1)
				errors.Add($"Class '{name}': MemoryWeight must be at least 1.");
			if (cls.SpoolWeight < 1)
				errors.Add($"Class '{name}': SpoolWeight must be at least 1.");
			if (cls.MemoryGuaranteePerPipelineBytes < 0)
				errors.Add($"Class '{name}': MemoryGuaranteePerPipelineBytes cannot be negative.");
		}

		long export = 0, process = 0, diskSegments = 0, memory = 0;
		var measured = new HashSet<string>(channels.Where(c => c.Role == ChannelRole.Memory).Select(c => c.Name));
		foreach (var channel in channels)
		{
			if (!options.Classes.TryGetValue(channel.Class, out var cls))
			{
				errors.Add(
					$"'{channel.Name}' names the class '{channel.Class}', which is not configured. Configured: {string.Join(", ", options.Classes.Keys)}."
				);
				continue;
			}
			switch (channel.Role)
			{
				case ChannelRole.Memory:
					memory += cls.MemoryGuaranteePerPipelineBytes;
					break;
				case ChannelRole.Process:
					process += cls.ProcessGuaranteePerChannel;
					if (options.MemoryMaxBytes > 0 && !measured.Contains(channel.Name))
						errors.Add(
							$"'{channel.Name}' has no size estimate for its events, so nothing would be charged to the memory budget: declare it with MeasuredBy."
						);
					if (channel.Concurrency > cls.MaxConcurrency)
						errors.Add(
							$"'{channel.Name}' processes {channel.Concurrency} batches at once, more than the {cls.MaxConcurrency} its class '{channel.Class}' allows."
						);
					break;
				case ChannelRole.Export:
					export += cls.ExportGuaranteePerChannel;
					if (channel.Concurrency > cls.MaxConcurrency)
						errors.Add(
							$"'{channel.Name}' exports {channel.Concurrency} batches at once, more than the {cls.MaxConcurrency} its class '{channel.Class}' allows."
						);
					break;
				case ChannelRole.Spool:
					diskSegments += cls.SpoolGuaranteeSegments;
					if (cls.SpoolGuaranteeSegments < 3)
						errors.Add(
							$"'{channel.Name}' has a spool whose class '{channel.Class}' guarantees {cls.SpoolGuaranteeSegments} segments: at least three are needed, two to write and read and room for the dead letters."
						);
					// two segments to write and read, and the dead letter queue's tenth of the spool
					if (options.SegmentBytes >= 1024 && cls.SpoolMaxBytes < 3 * options.SegmentBytes)
						errors.Add(
							$"'{channel.Name}' has a spool whose class '{channel.Class}' allows {cls.SpoolMaxBytes} bytes: at least three segments of {options.SegmentBytes} are needed, two to write and read and room for the dead letters."
						);
					break;
			}
		}

		if (export > options.ExportSlots)
			errors.Add($"The export guarantees of the output channels add up to {export}, more than the {options.ExportSlots} export slots.");
		if (process > options.ProcessSlots)
			errors.Add($"The processing guarantees of the input channels add up to {process}, more than the {options.ProcessSlots} processing slots.");
		if (options.MemoryMaxBytes > 0 && memory > options.MemoryMaxBytes)
			errors.Add($"The memory guarantees of the input channels add up to {memory} bytes, more than the {options.MemoryMaxBytes} of MemoryMaxBytes.");
		if (diskSegments > 0 && options.SegmentBytes > 0)
		{
			var segments = options.DiskMaxBytes / options.SegmentBytes;
			if (diskSegments > segments)
				errors.Add(
					$"The guarantees of the spools add up to {diskSegments} segments, more than the {segments} segments of DiskMaxBytes ({options.DiskMaxBytes} bytes of {options.SegmentBytes})."
				);
		}
		return errors;
	}

	/// <summary>Throws when <see cref="Check"/> finds anything, with every finding in the message.</summary>
	/// <exception cref="InvalidOperationException">The configuration breaks a rule.</exception>
	public static void Validate(PipelineHostOptions options, IReadOnlyCollection<ChannelPlan> channels)
	{
		var errors = Check(options, channels);
		if (errors.Count > 0)
			throw new InvalidOperationException(
				"The pipeline host is not configured soundly:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => " - " + e))
			);
	}
}
