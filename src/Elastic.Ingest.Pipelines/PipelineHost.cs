// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Elastic.Channels;
using Elastic.Channels.DiskSpooling;
using Microsoft.Extensions.Hosting;

namespace Elastic.Ingest.Pipelines;

/// <summary>Declares the outputs of an output only pipeline.</summary>
/// <typeparam name="T">What the outputs take.</typeparam>
public sealed class OutputPipelineBuilder<T> where T : class
{
	private readonly string _name;
	private readonly string _class;
	private readonly List<(string Name, int Concurrency, bool Spooled, Func<OutputContext, IPipelineOutput<T>> Create)> _outputs = [];

	internal OutputPipelineBuilder(string name, string @class)
	{
		_name = name;
		_class = @class;
	}

	/// <inheritdoc cref="PipelineBuilder{TIn,TOut}.AddOutput"/>
	public OutputPipelineBuilder<T> AddOutput(string name, Func<OutputContext, IPipelineOutput<T>> create, int concurrency = 1, bool spooled = false)
	{
		_outputs.Add((name, concurrency, spooled, create));
		return this;
	}

	internal IEnumerable<ChannelPlan> Plans()
	{
		foreach (var output in _outputs)
		{
			yield return new ChannelPlan($"{_name}/{output.Name}", _class, ChannelRole.Export, output.Concurrency);
			if (output.Spooled)
				yield return new ChannelPlan($"{_name}/{output.Name}", _class, ChannelRole.Spool, output.Concurrency);
		}
	}

	internal IPipeline Create(PipelineHost host)
	{
		var outputs = new List<IPipelineOutput<T>>();
		try
		{
			foreach (var output in _outputs)
				outputs.Add(output.Create(new OutputContext(host, _name, output.Name, _class, output.Concurrency)));
			return new OutputPipeline<T>(_name, _class, outputs);
		}
		catch
		{
			foreach (var output in outputs)
				output.Dispose();
			throw;
		}
	}
}

/// <summary>What an output factory is given to build its channel and its spool with: the class of the pipeline and the budgets it shares.</summary>
public sealed class OutputContext
{
	private readonly PipelineHost _host;

	internal OutputContext(PipelineHost host, string pipeline, string output, string @class, int concurrency)
	{
		_host = host;
		Pipeline = pipeline;
		Output = output;
		Class = @class;
		Concurrency = concurrency;
		ClassOptions = host.Options.Classes[@class];
	}

	/// <summary>The pipeline.</summary>
	public string Pipeline { get; }

	/// <summary>The output.</summary>
	public string Output { get; }

	/// <summary>The priority class.</summary>
	public string Class { get; }

	/// <summary>The concurrency the output declared, which the guards checked against the class.</summary>
	public int Concurrency { get; }

	/// <summary>What the class gives.</summary>
	public PriorityClassOptions ClassOptions { get; }

	/// <summary>The clock of the host.</summary>
	public TimeProvider TimeProvider => _host.TimeProvider;

	/// <summary>Sets the buffer options of an output channel from its class: the shared export limiter, the class's guarantee, the declared concurrency, the clock.</summary>
	public void Apply(BufferOptions options)
	{
		options.SharedExportLimiter = _host.ExportLimiter;
		options.ExportGuaranteedSlots = ClassOptions.ExportGuaranteePerChannel;
		options.ExportMaxConcurrency = Concurrency;
		options.TimeProvider = TimeProvider;
	}

	/// <summary>
	/// Creates the spool of this output, in its own directory, on the disk budget of the host with the guarantee and the weight of its class, and no larger
	/// than the class allows a spool to be. Give it to the channel with
	/// <c>BufferOptions.Spool</c>: the channel recovers it when it starts, and the output is sent again from where an earlier run stopped.
	/// </summary>
	public DiskSpool OpenSpool() => new(SpoolOptions());

	/// <summary>The options <see cref="OpenSpool"/> creates the spool with.</summary>
	internal DiskSpoolOptions SpoolOptions() =>
		new()
		{
			Directory = Path.Combine(_host.Options.SpoolDirectory, Pipeline, Output),
			SegmentMaxBytes = _host.Options.SegmentBytes,
			MaxBytes = ClassOptions.SpoolMaxBytes,
			Budget = _host.DiskBudget,
			BudgetGuarantee = ClassOptions.SpoolGuaranteeSegments,
			BudgetWeight = ClassOptions.SpoolWeight,
			FullMode = ClassOptions.SpoolFullMode,
			TimeProvider = TimeProvider
		};
}

/// <summary>Builds a host: declares pipelines and their outputs, checks the whole configuration, and only then creates anything.</summary>
public sealed class PipelineHostBuilder
{
	private readonly PipelineHostOptions _options;
	private readonly TimeProvider _time;
	private readonly List<Func<PipelineHost, IPipeline>> _pipelines = [];
	private readonly List<ChannelPlan> _plans = [];

	/// <param name="options">The totals and the classes.</param>
	/// <param name="timeProvider">The clock of everything the host creates. Defaults to the system clock.</param>
	public PipelineHostBuilder(PipelineHostOptions options, TimeProvider? timeProvider = null)
	{
		_options = options;
		_time = timeProvider ?? TimeProvider.System;
	}

	/// <summary>Adds a pipeline.</summary>
	/// <param name="name">Unique in the host; a directory name for the spools.</param>
	/// <param name="class">The priority class.</param>
	/// <param name="processor">The ETL step.</param>
	/// <param name="configure">Declares the outputs, and sets what is not the class's to decide.</param>
	/// <param name="processConcurrency">The batches processed at once.</param>
	public PipelineHostBuilder AddPipeline<TIn, TOut>(
		string name,
		string @class,
		BatchProcessor<TIn, TOut> processor,
		Action<PipelineBuilder<TIn, TOut>> configure,
		int processConcurrency = 1
	) where TIn : class where TOut : class
	{
		var builder = new PipelineBuilder<TIn, TOut>(name, @class, processor, processConcurrency);
		configure(builder);
		_plans.AddRange(builder.Plans());
		_pipelines.Add(host => builder.Create(host));
		return this;
	}

	/// <summary>Adds a pipeline whose ETL step is a LINQ query over each batch, see <see cref="Processors.Linq{TIn,TOut}"/>.</summary>
	public PipelineHostBuilder AddPipeline<TIn, TOut>(
		string name,
		string @class,
		Func<IEnumerable<TIn>, IEnumerable<TOut>> query,
		Action<PipelineBuilder<TIn, TOut>> configure,
		int processConcurrency = 1
	) where TIn : class where TOut : class => AddPipeline(name, @class, Processors.Linq(query), configure, processConcurrency);

	/// <summary>Adds a pipeline that is only outputs, written to directly with <see cref="OutputPipeline{T}.WriteAsync"/>.</summary>
	public PipelineHostBuilder AddOutputPipeline<T>(string name, string @class, Action<OutputPipelineBuilder<T>> configure) where T : class
	{
		var builder = new OutputPipelineBuilder<T>(name, @class);
		configure(builder);
		_plans.AddRange(builder.Plans());
		_pipelines.Add(host => builder.Create(host));
		return this;
	}

	/// <summary>Checks the configuration as a whole, then creates the budgets, the pipelines and their outputs.</summary>
	/// <exception cref="InvalidOperationException">The configuration breaks a rule: every broken rule is in the message.</exception>
	public PipelineHost Build()
	{
		PipelineHostGuards.Validate(_options, _plans);
		var host = new PipelineHost(_options, _time);
		try
		{
			foreach (var create in _pipelines)
				host.Add(create(host));
			return host;
		}
		catch
		{
			host.Dispose();
			throw;
		}
	}
}

/// <summary>Declares the outputs of one pipeline.</summary>
/// <typeparam name="TIn">What is written.</typeparam>
/// <typeparam name="TOut">What the outputs take.</typeparam>
public sealed class PipelineBuilder<TIn, TOut> where TIn : class where TOut : class
{
	private readonly string _name;
	private readonly string _class;
	private readonly BatchProcessor<TIn, TOut> _processor;
	private readonly int _processConcurrency;
	private readonly List<(string Name, int Concurrency, bool Spooled, Func<OutputContext, IPipelineOutput<TOut>> Create)> _outputs = [];
	private Action<PipelineInputOptions<TIn>>? _configureInput;
	private Func<TIn, int>? _size;
	private readonly List<(string Name, Func<IPipelineWriter<TIn>, CancellationToken, Task> Run, InputRestartOptions Restart)> _inputs = [];

	internal PipelineBuilder(string name, string @class, BatchProcessor<TIn, TOut> processor, int processConcurrency)
	{
		_name = name;
		_class = @class;
		_processor = processor;
		_processConcurrency = processConcurrency;
	}

	/// <summary>Adds an output. <paramref name="concurrency"/> and <paramref name="spooled"/> are declared so the host can check its configuration before it creates anything.</summary>
	public PipelineBuilder<TIn, TOut> AddOutput(string name, Func<OutputContext, IPipelineOutput<TOut>> create, int concurrency = 1, bool spooled = false)
	{
		_outputs.Add((name, concurrency, spooled, create));
		return this;
	}

	/// <summary>
	/// Adds an input that pulls: <paramref name="run"/> reads from somewhere and writes to the pipeline until it is cancelled, or returns when it has nothing more.
	/// The host starts it after every output is up, restarts it when it throws (see <see cref="InputRestartOptions"/>), and stops it before anything is drained.
	/// </summary>
	public PipelineBuilder<TIn, TOut> AddInput(string name, Func<IPipelineWriter<TIn>, CancellationToken, Task> run, InputRestartOptions? restart = null)
	{
		_inputs.Add((name, run, restart ?? new InputRestartOptions()));
		return this;
	}

	/// <summary>Sets what the class does not decide on the channel that batches single events, such as its buffer sizes. It is only created when the first single event is written.</summary>
	public PipelineBuilder<TIn, TOut> ConfigureInput(Action<PipelineInputOptions<TIn>> configure)
	{
		_configureInput = configure;
		return this;
	}

	/// <summary>
	/// Says how many bytes an event is, so the input can be charged to the host's memory budget: a write waits (or <c>TryWrite</c> returns false) when the class has
	/// no room, and the bytes go back when the batch has been through the processor and taken by every output. An estimate is enough; it is not measured on the heap.
	/// </summary>
	public PipelineBuilder<TIn, TOut> MeasuredBy(Func<TIn, int> size)
	{
		_size = size;
		return this;
	}

	internal IEnumerable<ChannelPlan> Plans()
	{
		yield return new ChannelPlan($"{_name} (input)", _class, ChannelRole.Process, _processConcurrency);
		if (_size != null)
			yield return new ChannelPlan($"{_name} (input)", _class, ChannelRole.Memory, _processConcurrency);
		foreach (var output in _outputs)
		{
			yield return new ChannelPlan($"{_name}/{output.Name}", _class, ChannelRole.Export, output.Concurrency);
			if (output.Spooled)
				yield return new ChannelPlan($"{_name}/{output.Name}", _class, ChannelRole.Spool, output.Concurrency);
		}
	}

	internal IPipeline Create(PipelineHost host)
	{
		var outputs = new List<IPipelineOutput<TOut>>();
		try
		{
			foreach (var output in _outputs)
				outputs.Add(output.Create(new OutputContext(host, _name, output.Name, _class, output.Concurrency)));

			var cls = host.Options.Classes[_class];
			var slots = host.ProcessLimiter.Register(cls.ProcessGuaranteePerChannel);
			MemoryAdmission<TIn>? admission = null;
			if (host.MemoryBudget is { } memory && _size != null)
				admission = new MemoryAdmission<TIn>(memory, memory.Register(cls.MemoryGuaranteePerPipelineBytes, cls.MemoryWeight), _size);
			var core = new PipelineCore<TIn, TOut>(_processor, outputs, host.TimeProvider, slots, _processConcurrency, admission, host.CpuBudgetOf(_class));
			return new Pipeline<TIn, TOut>(
				_name,
				_class,
				core,
				() =>
				{
					var options = new PipelineInputOptions<TIn>
					{
						DisableDiagnostics = true
					};
					options.BufferOptions.ExportMaxConcurrency = _processConcurrency;
					options.BufferOptions.AdaptiveConcurrency = null;
					options.BufferOptions.ExportMaxRetries = 0;
					options.BufferOptions.TimeProvider = host.TimeProvider;
					_configureInput?.Invoke(options);
					return new PipelineInputChannel<TIn, TOut>(options, core);
				},
				_inputs,
				host.TimeProvider
			);
		}
		catch
		{
			foreach (var output in outputs)
				output.Dispose();
			throw;
		}
	}
}

/// <summary>
/// Many pipelines in one process, with the budgets they share: export slots, processing slots and memory, each split by priority class. It is an
/// <see cref="IHostedService"/>: it starts the outputs (their spools replay what a run left), and on stop it drains the inputs through the processors into
/// the outputs, then the outputs, and writes the final checkpoints.
/// </summary>
public sealed class PipelineHost : IHostedService, IDisposable
{
	private readonly List<IPipeline> _pipelines = [];
	private readonly Dictionary<string, CpuBudget> _cpu = new(StringComparer.OrdinalIgnoreCase);

	internal PipelineHost(PipelineHostOptions options, TimeProvider timeProvider)
	{
		Options = options;
		TimeProvider = timeProvider;
		ExportLimiter = new ExportConcurrencyLimiter(options.ExportSlots);
		ProcessLimiter = new ExportConcurrencyLimiter(options.ProcessSlots);
		if (options.MemoryMaxBytes > 0)
			MemoryBudget = new GuaranteedBudget(options.MemoryMaxBytes, BudgetOrder.Weighted);
		if (options.SegmentBytes > 0 && options.DiskMaxBytes / options.SegmentBytes > 0)
			DiskBudget = new GuaranteedBudget(options.DiskMaxBytes / options.SegmentBytes, BudgetOrder.Weighted);
		foreach (var entry in options.Classes)
			if (entry.Value.MaxCpuCores > 0)
				_cpu[entry.Key] = new CpuBudget(entry.Value.MaxCpuCores, entry.Value.CpuBurst, timeProvider);
	}

	// one bucket for all the pipelines of a class
	internal CpuBudget? CpuBudgetOf(string @class) => _cpu.TryGetValue(@class, out var budget) ? budget : null;

	/// <summary>The limits the host was built with.</summary>
	public PipelineHostOptions Options { get; }

	/// <summary>The clock.</summary>
	public TimeProvider TimeProvider { get; }

	/// <summary>The export slots of all output channels.</summary>
	public ExportConcurrencyLimiter ExportLimiter { get; }

	/// <summary>The processing slots of all input channels.</summary>
	public ExportConcurrencyLimiter ProcessLimiter { get; }

	/// <summary>The bytes the input channels may hold between them, or null when the host has no memory budget.</summary>
	public GuaranteedBudget? MemoryBudget { get; }

	/// <summary>The segments of <see cref="PipelineHostOptions.DiskMaxBytes"/> the spools of all pipelines share, one unit a segment. Null when the disk holds less than a segment.</summary>
	public GuaranteedBudget? DiskBudget { get; }

	/// <summary>The pipelines.</summary>
	public IReadOnlyList<IPipeline> Pipelines => _pipelines;

	/// <summary>How long a stop waits for each input to be processed. Defaults to 30 seconds.</summary>
	public TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(30);

	internal void Add(IPipeline pipeline) => _pipelines.Add(pipeline);

	/// <summary>Finds a pipeline by name.</summary>
	public Pipeline<TIn, TOut> Get<TIn, TOut>(string name) where TIn : class where TOut : class => (Pipeline<TIn, TOut>)_pipelines.First(p => p.Name == name);

	/// <summary>Finds an output only pipeline by name.</summary>
	public OutputPipeline<T> GetOutputPipeline<T>(string name) where T : class => (OutputPipeline<T>)_pipelines.First(p => p.Name == name);

	/// <inheritdoc />
	public Task StartAsync(CancellationToken cancellationToken)
	{
		// the outputs first, so the spools of a former run are sending before anything new is read
		foreach (var pipeline in _pipelines)
			pipeline.Start();
		foreach (var pipeline in _pipelines)
			pipeline.StartInputs();
		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public async Task StopAsync(CancellationToken cancellationToken)
	{
		// the inputs that pull stop first, all of them, so that nothing is written while the pipelines are drained
		await Task.WhenAll(_pipelines.Select(p => p.StopInputsAsync(cancellationToken))).ConfigureAwait(false);
		// highest class first: when the stop is cut short, what is left unflushed is the lowest class's
		foreach (var pipeline in _pipelines.OrderByDescending(p => Options.Classes[p.PriorityClass].Priority))
			await pipeline.DrainAsync(DrainTimeout, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public void Dispose()
	{
		foreach (var pipeline in _pipelines)
			pipeline.Dispose();
	}
}
