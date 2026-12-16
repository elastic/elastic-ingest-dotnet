// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Ingest.Pipelines;

/// <summary>What an input that pulls writes to: the pipeline, without its output type.</summary>
/// <typeparam name="TIn">What is written.</typeparam>
public interface IPipelineWriter<TIn>
{
	/// <summary>Processes a batch where it is written, and returns when every output took the result. This is what a loop that reads pages of events uses.</summary>
	ValueTask WriteBatchAsync(ReadOnlyMemory<TIn> batch, CancellationToken ctx = default);

	/// <summary>Writes one event to the channel that batches single events. Returns false when it, or the memory budget of the class, has no room.</summary>
	bool TryWrite(TIn item);

	/// <summary>Writes one event to the channel that batches single events, waiting for room.</summary>
	Task<bool> WaitToWriteAsync(TIn item, CancellationToken ctx = default);
}

/// <summary>How a failing input is started again.</summary>
public sealed class InputRestartOptions
{
	/// <summary>The wait before the first restart. Defaults to one second.</summary>
	public TimeSpan InitialBackoff { get; set; } = TimeSpan.FromSeconds(1);

	/// <summary>The longest wait between restarts. Defaults to one minute.</summary>
	public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(1);

	/// <summary>What the wait is multiplied by after each failure. Defaults to 2.</summary>
	public double Multiplier { get; set; } = 2;

	/// <summary>An input that ran this long before it failed is healthy: its next wait is <see cref="InitialBackoff"/> again. Defaults to 30 seconds.</summary>
	public TimeSpan HealthyAfter { get; set; } = TimeSpan.FromSeconds(30);

	/// <summary>
	/// How much of each wait may be taken off at random, from 0 to 1: a wait is its length times one minus <see cref="Jitter"/> times a random number from 0 up to
	/// 1, so 0.5 makes a wait of two seconds anything from one to two. Inputs that failed together then do not start again together. Defaults to 0, no jitter, and
	/// the waits are exact. The waits still double from the length without jitter.
	/// </summary>
	public double Jitter { get; set; }

	/// <summary>The random numbers from 0 up to 1 that <see cref="Jitter"/> uses. A new <see cref="Random"/> of the input when null; for a test to choose them.</summary>
	public Func<double>? JitterSource { get; set; }

	/// <summary>Called with every exception the input fails with, before it waits. An exception it throws is ignored.</summary>
	public Action<Exception>? OnFailure { get; set; }
}

/// <summary>
/// An input that pulls (a file tailer, a consumer): a loop that reads from somewhere and writes to its pipeline. The host runs it after the outputs are up, restarts it
/// when it throws, waiting longer after each failure and starting again from the short wait once it ran healthy, and stops it before anything is drained. A loop
/// that returns is finished and is not restarted. The waits are on the clock of the host. While the loop is waiting for something to read there is nothing else running.
/// </summary>
public sealed class PipelineInput : IDisposable
{
	private readonly Func<CancellationToken, Task> _body;
	private readonly InputRestartOptions _options;
	private readonly TimeProvider _time;
	private CancellationTokenSource? _stop;
	private Task? _task;
	private int _starts;
	private int _failures;
	private volatile bool _running;
	private volatile bool _completed;
	private volatile Exception? _lastError;
	private readonly Func<double>? _jitterSource;

	internal PipelineInput(string name, Func<CancellationToken, Task> body, InputRestartOptions options, TimeProvider time)
	{
		Name = name;
		_body = body;
		_options = options;
		_time = time;
		if (options.Jitter is < 0 or > 1 || double.IsNaN(options.Jitter))
			throw new ArgumentOutOfRangeException(nameof(options), options.Jitter, "The jitter of an input is from 0 to 1.");
		if (options.Jitter > 0)
			_jitterSource = options.JitterSource ?? new Random().NextDouble;
	}

	/// <summary>The name of the input.</summary>
	public string Name { get; }

	/// <summary>Whether the loop is running now: false while it waits to be restarted, and after it finished or was stopped.</summary>
	public bool IsRunning => _running;

	/// <summary>Whether the loop returned by itself, which is the end of the input.</summary>
	public bool IsCompleted => _completed;

	/// <summary>How many times the loop was started.</summary>
	public int Starts => Volatile.Read(ref _starts);

	/// <summary>How many times the loop was started again after it failed.</summary>
	public int Restarts => Math.Max(0, Starts - 1);

	/// <summary>How many times the loop threw.</summary>
	public int Failures => Volatile.Read(ref _failures);

	/// <summary>The last exception the loop threw, or null.</summary>
	public Exception? LastError => _lastError;

	internal void Start()
	{
		if (_task is not null)
			return;
		_stop = new CancellationTokenSource();
		var stop = _stop.Token;
		_task = Task.Run(() => SuperviseAsync(stop));
	}

	internal async Task StopAsync(CancellationToken ctx)
	{
		if (_task is null || _stop is null)
			return;
#pragma warning disable VSTHRD103 // CancellationTokenSource.Cancel: the callbacks are ours and short, and CancelAsync does not exist on the netstandard targets
		_stop.Cancel();
#pragma warning restore VSTHRD103
		// the loop is stopped by its token; a stop that is cut short leaves it to finish by itself
		var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var registration = ctx.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false), finished);
		_ = _task.ContinueWith(static (_, state) => ((TaskCompletionSource<bool>)state!).TrySetResult(true), finished, TaskScheduler.Default);
#pragma warning disable VSTHRD003 // the completion source is owned by this method
		_ = await finished.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
	}

	/// <inheritdoc />
	public void Dispose()
	{
		_stop?.Dispose();
		_stop = null;
	}

	private async Task SuperviseAsync(CancellationToken stop)
	{
		var backoff = _options.InitialBackoff;
		while (!stop.IsCancellationRequested)
		{
			_ = Interlocked.Increment(ref _starts);
			var began = _time.GetTimestamp();
			_running = true;
			try
			{
				await _body(stop).ConfigureAwait(false);
				_completed = true;
				return;
			}
			catch (OperationCanceledException) when (stop.IsCancellationRequested)
			{
				return;
			}
			catch (Exception e)
			{
				_ = Interlocked.Increment(ref _failures);
				_lastError = e;
				Report(e);
			}
			finally
			{
				_running = false;
			}

			var ranFor = TimeSpan.FromSeconds((double)(_time.GetTimestamp() - began) / _time.TimestampFrequency);
			if (ranFor >= _options.HealthyAfter)
				backoff = _options.InitialBackoff;
			try
			{
				await Delays.DelayAsync(
					_time,
					_jitterSource is null ? backoff : TimeSpan.FromTicks((long)(backoff.Ticks * (1 - _options.Jitter * _jitterSource()))),
					stop
				).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return;
			}
			backoff = TimeSpan.FromTicks(Math.Min(_options.MaxBackoff.Ticks, (long)(backoff.Ticks * _options.Multiplier)));
		}
	}

	private void Report(Exception e)
	{
		try
		{
			_options.OnFailure?.Invoke(e);
		}
		catch
		{
			// a callback that throws must not end the supervision
		}
	}
}
