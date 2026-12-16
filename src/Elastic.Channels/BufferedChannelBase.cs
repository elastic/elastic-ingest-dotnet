// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Globalization;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Elastic.Channels.Buffers;
using Elastic.Channels.Diagnostics;
using Elastic.Channels.Spool;

namespace Elastic.Channels;

/// <summary> Represents a buffered channel implementation</summary>
/// <typeparam name="TEvent">The type of data to be written</typeparam>
public interface IBufferedChannel<in TEvent> : IDisposable
{
	/// <summary>
	/// Tries to write <paramref name="item"/> to the inbound channel.
	/// <para>Returns immediately if successful or unsuccessful</para>
	/// </summary>
	/// <returns>A bool indicating if the write was successful</returns>
	bool TryWrite(TEvent item);

	/// <summary>
	/// Waits for availability on the inbound channel before attempting to write <paramref name="item"/>.
	/// </summary>
	/// <returns>A bool indicating if the write was successful</returns>
	Task<bool> WaitToWriteAsync(TEvent item, CancellationToken ctx = default);

	/// <summary>
	/// Waits for availability on the inbound channel before attempting to write each item in <paramref name="events"/>.
	/// </summary>
	/// <returns>A bool indicating if all writes were successful</returns>
	Task<bool> WaitToWriteManyAsync(IEnumerable<TEvent> events, CancellationToken ctx = default);

	/// <summary>
	/// Tries to write many <paramref name="events"/> to the channel returning true if ALL messages were written successfully
	/// </summary>
	bool TryWriteMany(IEnumerable<TEvent> events);

	/// <inheritdoc cref="IChannelDiagnosticsListener"/>
	IChannelDiagnosticsListener? DiagnosticsListener { get; }
}

/// <summary>
/// The common base implementation of <see cref="IBufferedChannel{TEvent}"/> that all implementations inherit from.
/// <para>This sets up the <see cref="InChannel"/> and <see cref="OutChannel"/> and the implementation that coordinates moving
/// data from one to the other</para>
/// </summary>
/// <typeparam name="TChannelOptions">Concrete channel options implementation</typeparam>
/// <typeparam name="TEvent">The type of data we are looking to <see cref="ExportAsync"/></typeparam>
/// <typeparam name="TResponse">The type of responses we are expecting to get back from <see cref="ExportAsync"/></typeparam>
public abstract partial class BufferedChannelBase<TChannelOptions, TEvent, TResponse> : ChannelWriter<TEvent>, IBufferedChannel<TEvent> where TChannelOptions : ChannelOptionsBase<TEvent, TResponse> where TResponse : class, new() where TEvent : class
{
	private Task? _inTask;
	private Task? _outTask;
	// serializes the start of the loops with Dispose, so a channel is never started while it is being disposed
	private readonly LockObject _startLock = new();
	private readonly CountdownEvent? _signal;
	private readonly ExportConcurrencyLimiter.Registration? _exportSlots;
	private readonly AdaptiveController? _adaptive;
	private readonly long _startedAt;

	private readonly ChannelCallbackInvoker<TEvent, TResponse> _callbacks;

	/// <inheritdoc cref="IChannelDiagnosticsListener"/>
	public IChannelDiagnosticsListener? DiagnosticsListener { get; }

	/// <summary>The channel options currently in use</summary>
	public TChannelOptions Options { get; }

	/// <summary>The clock of this channel, <see cref="BufferOptions.TimeProvider"/>.</summary>
	internal TimeProvider TimeProvider => Options.BufferOptions.TimeProvider;

	/// <summary> An overall cancellation token that may be externally provided </summary>
	protected CancellationTokenSource TokenSource { get; }

	/// <summary>Internal cancellation token for signalling that all publishing activity has completed.</summary>
	private readonly CancellationTokenSource _exitCancelSource = new();

	private Channel<IOutboundBuffer<TEvent>> OutChannel { get; }
	private Channel<TEvent?> InChannel { get; }
	private BufferOptions BufferOptions => Options.BufferOptions;

	private readonly ChannelMetrics? _metrics;

	private long _inflightEvents;
	/// <summary> The number of inflight events </summary>
	public long InflightEvents => _inflightEvents;

	// Items that were accepted and have not reached an end yet: exported (also after retries), reported as exhausted, or dropped.
	// Unlike _inflightEvents, which stops counting an item when it moves to the inbound buffer, this covers the whole way through
	// the inbound buffer, the outbound channel and the export. Only when it reaches zero is the channel drained.
	private long _pendingItems;
	private bool IsIdle => Interlocked.Read(ref _pendingItems) == 0;

	// Where the channel is in its life. NotStarted until the first write (or a completion): a channel that is only pulled from, or never used,
	// starts no threads. Running until TryComplete (or WaitForDrainAsync, which completes) closes the inbound channel,
	// Completing until the last accepted item reached an end, then Drained. Dispose ends it from any state.
	private int _phase = (int)ChannelPhase.NotStarted;
	private readonly TaskCompletionSource<bool> _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

	private bool TryTransition(ChannelPhase from, ChannelPhase to) => Interlocked.CompareExchange(ref _phase, (int)to, (int)from) == (int)from;

	/// <summary>An accepted item reached an end. When it was the last one of a completing channel, the channel is drained.</summary>
	private void ReleasePending(long count)
	{
		if (Interlocked.Add(ref _pendingItems, -count) == 0)
			SettleDrain();
	}

	private void HoldPending(long count) => Interlocked.Add(ref _pendingItems, count);

	private void SettleDrain()
	{
		if (IsIdle && _recovered.Task.IsCompleted && TryTransition(ChannelPhase.Completing, ChannelPhase.Drained))
			_drained.TrySetResult(true);
	}

	/// <summary> Current number of tasks handling exporting the events </summary>
	public int ExportTasks => _gate.Running;

	/// <summary>
	/// The effective concurrency.
	/// <para>Either the  configured concurrency <see cref="Channels.BufferOptions.ExportMaxConcurrency"/> or the calculated concurrency.</para>
	/// </summary>
	public int MaxConcurrency { get; }

	/// <summary>The ceiling of the default <see cref="MaxConcurrency"/>, which <see cref="Channels.BufferOptions.ExportMaxConcurrency"/> overrides.</summary>
	public const int DefaultMaxExportConcurrency = 128;

	/// <summary>
	/// The number of exports that may run at the same time now: <see cref="MaxConcurrency"/>, or less while
	/// <see cref="Channels.BufferOptions.AdaptiveConcurrency"/> is holding the channel back.
	/// </summary>
	public int ExportConcurrencyTarget => _adaptive?.Target ?? MaxConcurrency;

	/// <summary>
	/// The effective batch export size.
	/// <para>Either the  configured concurrency <see cref="Channels.BufferOptions.OutboundBufferMaxSize"/> or the calculated size.</para>
	/// <para>If the configured <see cref="Channels.BufferOptions.OutboundBufferMaxSize"/> exceeds (<see cref="Channels.BufferOptions.InboundBufferMaxSize"/> / <see cref="MaxConcurrency"/>)</para>
	/// <para>the batch export size will be lowered to (<see cref="Channels.BufferOptions.InboundBufferMaxSize"/> / <see cref="MaxConcurrency"/>) to ensure we saturate <see cref="MaxConcurrency"/></para>
	/// </summary>
	public int BatchExportSize { get; }

	/// <summary>
	/// If <see cref="Channels.BufferOptions.BoundedChannelFullMode"/> is set to <see cref="BoundedChannelFullMode.Wait"/>
	/// and <see cref="InflightEvents"/> approaches <see cref="Channels.BufferOptions.InboundBufferMaxSize"/>
	/// <see cref="WaitToWriteAsync(System.Threading.CancellationToken)"/> will block until <see cref="InflightEvents"/> drops with atleast this size
	/// </summary>
	public int DrainSize { get; }

	private int _inflightExportOperations;
	/// <summary> Outstanding export operations </summary>
	public int InflightExportOperations => _inflightExportOperations;
	private readonly CountdownEvent _waitForOutboundRead;
	private readonly ExportGate _gate;
	// the exports the push loop started and did not see end, awaited when the outbound channel completes
	private List<Task> _taskList;

	/// <summary>Whether the first write started the loops: false for a channel that was only pulled from, completed or disposed before that.</summary>
	internal bool LoopsStarted => Volatile.Read(ref _outTask) is not null;

	/// <summary> </summary>
	public bool OutboundStarted => _waitForOutboundRead.IsSet;

	internal InboundBuffer<TEvent> InboundBuffer { get; }

	/// <inheritdoc cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}"/>
	protected BufferedChannelBase(TChannelOptions options) : this(options, null)
	{ }

	/// <inheritdoc cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}"/>
	protected BufferedChannelBase(TChannelOptions options, ICollection<IChannelCallbacks<TEvent, TResponse>>? callbackListeners)
	{
		TokenSource = options.CancellationToken.HasValue
			? CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken.Value)
			: new CancellationTokenSource();
		Options = options;

		var listeners = callbackListeners == null
			? [
				Options
			]
			: callbackListeners.Concat([
				Options
			]).ToArray();
		DiagnosticsListener = listeners.Select(l => (l is IChannelDiagnosticsListener c) ? c : null).FirstOrDefault(e => e != null);
		if (DiagnosticsListener == null && !options.DisableDiagnostics)
		{
			// if no debug listener was already provided but was requested explicitly create one.
			var l = new ChannelDiagnosticsListener<TEvent, TResponse>(GetType().Name);
			DiagnosticsListener = l;
			listeners = listeners.Concat([
				l
			]).ToArray();
		}
		_callbacks = new ChannelCallbackInvoker<TEvent, TResponse>(listeners);

		var maxIn = Math.Max(Math.Max(1, BufferOptions.InboundBufferMaxSize), BufferOptions.OutboundBufferMaxSize);
		var defaultMaxOut = Math.Max(1, BufferOptions.OutboundBufferMaxSize);
		var calculatedConcurrency = (int)Math.Ceiling(maxIn / (double)defaultMaxOut);
		// Exporting is waiting for the server, not computing, so the cores of this machine say nothing about how many exports are useful.
		// The buffer sizes limit what is in flight; the ceiling only keeps a huge inbound buffer from asking for thousands of exports.
		var defaultConcurrency = DefaultMaxExportConcurrency;
		MaxConcurrency = BufferOptions.ExportMaxConcurrency ?? Math.Min(calculatedConcurrency, defaultConcurrency);

		// The minimum out buffer the max of (1 or OutboundBufferMaxSize) as long as it does not exceed InboundBufferMaxSize / (MaxConcurrency * 2)
		BatchExportSize = Math.Max(1, Math.Min(BufferOptions.InboundBufferMaxSize / (MaxConcurrency), Math.Max(1, BufferOptions.OutboundBufferMaxSize)));
		DrainSize = Math.Min(100_000, Math.Min(BatchExportSize * 2, maxIn / 2));

		_taskList = new List<Task>(MaxConcurrency * 2);
		_gate = new ExportGate(() => ExportConcurrencyTarget);

		_signal = options.BufferOptions.WaitHandle;
		_exportSlots = options.BufferOptions.SharedExportLimiter?.Register(options.BufferOptions.ExportGuaranteedSlots);
		_startedAt = TimeProvider.GetTimestamp();
		_adaptive = options.BufferOptions.AdaptiveConcurrency is { } adaptive ? new AdaptiveController(adaptive, MaxConcurrency) : null;
		_waitForOutboundRead = new CountdownEvent(1);
		OutChannel = Channel.CreateBounded<IOutboundBuffer<TEvent>>(new BoundedChannelOptions(MaxConcurrency * 4)
		{
			SingleReader = false,
			SingleWriter = true,
			// Stephen Toub comment: https://github.com/dotnet/runtime/issues/26338#issuecomment-393720727
			// AFAICT this is fine since we run in a dedicated long running task.
			AllowSynchronousContinuations = true,
			// wait does not block it simply signals that Writer.TryWrite should return false and be retried
			// DropWrite will make `TryWrite` always return true, which is not what we want.
			FullMode = BoundedChannelFullMode.Wait
		});

		_metrics = options.EnableMetrics
			? new ChannelMetrics(
				options.MetricsName ?? GetType().Name,
				options.MetricsTags,
				() => Interlocked.Read(ref _pendingItems),
				() => Volatile.Read(ref _inflightExportOperations),
				() => ExportConcurrencyTarget,
				_exportSlots is null ? null : () => _exportSlots.HeldSlots
			)
			: null;

		//we don't expose the fact TEvent is nullable to the consumer
		Action<TEvent?> itemDropped = e =>
		{
			if (e is null)
				return;
			// a dropped item was counted when it was written, and it will never be read
			Interlocked.Decrement(ref _inflightEvents);
			SignalRoom();
			_metrics?.Dropped();
			ReleasePending(1);
			options.BufferItemDropped?.Invoke(e);
		};
		InChannel = Channel.CreateBounded<TEvent?>(
			new BoundedChannelOptions(maxIn)
			{
				SingleReader = true,
				SingleWriter = false,
				// Stephen Toub comment: https://github.com/dotnet/runtime/issues/26338#issuecomment-393720727
				// AFAICT this is fine since we run in a dedicated long running task.
				AllowSynchronousContinuations = true,
				// wait does not block it simply signals that Writer.TryWrite should return false and be retried
				// DropWrite will make `TryWrite` always return true, which is not what we want.
				FullMode = options.BufferOptions.BoundedChannelFullMode
			},
			itemDropped
		);

		InboundBuffer = new InboundBuffer<TEvent>(BatchExportSize, BufferOptions.OutboundBufferMaxLifetime, TimeProvider);

		InitializeSpool();
	}

	/// <summary>The first write starts the two loops; a channel that was completed or disposed before that never does.</summary>
	private void EnsureStarted()
	{
		if (Volatile.Read(ref _phase) != (int)ChannelPhase.NotStarted)
			return;
		lock (_startLock)
		{
			if (!TryTransition(ChannelPhase.NotStarted, ChannelPhase.Running))
				return;
			if (_spool is not null)
				_spoolTask = Task.Run(ConsumeSpoolAsync);
			_outTask = Task.Factory.StartNew(
				async () => await ConsumeOutboundEventsAsync().ConfigureAwait(false),
				CancellationToken.None,
				TaskCreationOptions.LongRunning | TaskCreationOptions.PreferFairness,
				TaskScheduler.Default
			);

			_inTask = Task.Factory.StartNew(
				async () => await ConsumeInboundEventsAsync(BatchExportSize, BufferOptions.OutboundBufferMaxLifetime).ConfigureAwait(false),
				CancellationToken.None,
				TaskCreationOptions.LongRunning | TaskCreationOptions.PreferFairness,
				TaskScheduler.Default
			);
		}
	}

	/// <summary>
	/// All subclasses of <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}"/> need to at a minimum
	/// implement this method to export buffered collection of <see cref="OutChannel"/>
	/// </summary>
	protected abstract Task<TResponse> ExportAsync(ArraySegment<TEvent> buffer, CancellationToken ctx = default);

#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
	/// <summary>
	/// Notifies all registered callback listeners that a single event's serialized size exceeds
	/// <see cref="BufferOptions.OutboundBufferMaxBytes"/>. The event is still exported (best-effort).
	/// Called by channel implementations from within <see cref="ExportAsync"/>.
	/// </summary>
	protected void NotifyItemExceedsBytesBudget(TEvent @event, long bytes) =>
		_callbacks.ItemExceedsBytesBudgetCallback?.Invoke(@event, bytes);
#endif

	/// <inheritdoc cref="ChannelWriter{T}.WaitToWriteAsync"/>
	public override async ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
	{
		EnsureStarted();
		if (BufferOptions.BoundedChannelFullMode == BoundedChannelFullMode.Wait && _inflightEvents >= BufferOptions.InboundBufferMaxSize - DrainSize)
		{
			_metrics?.WriteBlocked();
			// Waits up to a second in all for room. A wait ends when the reader made room, or after 100ms in any case, as the poll it replaces did.
			var started = TimeProvider.GetTimestamp();
			while (_inflightEvents >= BufferOptions.InboundBufferMaxSize - DrainSize && TimeProvider.GetElapsedTime(started) < MaxWaitForRoom)
				await WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
		}
		return await InChannel.Writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false);
	}

	private static readonly TimeSpan MaxWaitForRoom = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan RoomPoll = TimeSpan.FromMilliseconds(100);

	// Writers that wait for room, and the signal the reader gives when it made some. A signal is only created while a writer waits.
	private readonly object _roomLock = new();
	private TaskCompletionSource<bool>? _roomSignal;
	private int _writersWaiting;

	private bool HasRoom => _inflightEvents < BufferOptions.InboundBufferMaxSize - DrainSize;

	private async Task WaitForRoomAsync(CancellationToken cancellationToken)
	{
		Task<bool> signal;
		lock (_roomLock)
		{
			// counted before the check, under the lock the signal takes: room made after the check finds the signal to complete
			_writersWaiting++;
			if (HasRoom)
			{
				_writersWaiting--;
				return;
			}
			signal = (_roomSignal ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
		}
		try
		{
			_ = await TimeProvider.WaitAsync(signal, RoomPoll, cancellationToken).ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			// no room made yet: the caller looks again
		}
		finally
		{
			lock (_roomLock)
				_writersWaiting--;
		}
	}

	/// <summary>Wakes the writers that wait for room. Nothing to do, and no lock, when none waits.</summary>
	private void SignalRoom()
	{
		if (Volatile.Read(ref _writersWaiting) == 0)
			return;
		TaskCompletionSource<bool>? signal;
		lock (_roomLock)
		{
			signal = _roomSignal;
			_roomSignal = null;
		}
		_ = signal?.TrySetResult(true);
	}

	/// <summary>
	/// Educated guess for how long we should wait for an outgoing export.
	/// Defaults to 1s
	/// </summary>
	protected virtual TimeSpan DrainRequestTimeout => TimeSpan.FromSeconds(1);

	/// <summary>
	/// Completes the channel and waits until every item accepted so far reached an end: exported, reported as exhausted or dropped.
	/// <para>Asynchronous: no thread is blocked while waiting, whatever the wait.</para>
	/// <para>This is not a flush. It ends the channel: the inbound side is closed, so <see cref="TryWrite"/> and <c>WaitToWriteAsync</c> return
	/// <c>false</c> afterwards, without an exception. Call it once, when the writing is over, and create a new channel for the next run.</para>
	/// </summary>
	/// <param name="maxWait">
	/// The longest to wait. When not given, an estimate from <see cref="DrainRequestTimeout"/> and the number of exports still
	/// to run, plus the backoff the retries of those exports wait, so an export that never finishes does not hold the caller forever.
	/// </param>
	/// <param name="ctx">Cancels the wait with an <see cref="OperationCanceledException"/>.</param>
	/// <returns><c>true</c> when the channel drained, <c>false</c> when <paramref name="maxWait"/> passed, or the channel was disposed, first.</returns>
#pragma warning disable VSTHRD003 // the task awaited is the TaskCompletionSource this channel completes itself
	public async ValueTask<bool> WaitForDrainAsync(TimeSpan? maxWait = null, CancellationToken ctx = default)
	{
		_ = TryComplete();
		SettleDrain();

		var limit = maxWait ?? ExpectedDrainTime();
		try
		{
			return await TimeProvider.WaitAsync(_drained.Task, limit, ctx).ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			return false;
		}
	}

	private TimeSpan ExpectedDrainTime()
	{
		var batches = (long)Math.Ceiling(Math.Max(0, Interlocked.Read(ref _pendingItems)) / (double)BatchExportSize);
		var exportsToRun = batches + MaxConcurrency;
		// a batch whose items are retried sleeps its backoff before every new attempt, in its export slot: the batches that run
		// together wait together, so the waits add up per round of exports and not per batch
		var backoff = 0L;
		for (var i = 0; i < Options.BufferOptions.ExportMaxRetries; i++)
			backoff += Options.BufferOptions.ExportBackoffPeriod(i).Ticks;
		var rounds = Math.Max(1, (batches + MaxConcurrency - 1) / MaxConcurrency);
		return TimeSpan.FromTicks(DrainRequestTimeout.Ticks * exportsToRun + backoff * rounds);
	}

#pragma warning restore VSTHRD003

	/// <inheritdoc cref="ChannelWriter{T}.TryComplete"/>
	public override bool TryComplete(Exception? error = null)
	{
		var completed = InChannel.Writer.TryComplete(error);
		if (completed)
		{
			_completeRequested = true;
			// A spool that has not recovered may have a backlog that needs the loops: the recovery finishes what this started.
			if (_spool is not null && !_recovered.Task.IsCompleted)
				return completed;
			// from NotStarted the loops never ran and never will: there is nothing in the buffers to finish
			_ = TryTransition(ChannelPhase.Running, ChannelPhase.Completing) || TryTransition(ChannelPhase.NotStarted, ChannelPhase.Completing);
			SettleDrain();
		}
		return completed;
	}

	/// <inheritdoc cref="ChannelWriter{T}.TryWrite"/>
	public override bool TryWrite(TEvent item)
	{
		EnsureStarted();
		// Counted before it can be read: the reader takes the count off again, so counting after the write could see it go below zero.
		Interlocked.Increment(ref _inflightEvents);
		Interlocked.Increment(ref _pendingItems);
		if (InChannel.Writer.TryWrite(item))
		{
			_metrics?.Published();
			_callbacks.PublishToInboundChannelCallback?.Invoke();
			return true;
		}
		Interlocked.Decrement(ref _inflightEvents);
		ReleasePending(1);
		_metrics?.PublishFailed();
		_callbacks.PublishToInboundChannelFailureCallback?.Invoke();
		return false;
	}


	/// <inheritdoc cref="IBufferedChannel{TEvent}.WaitToWriteManyAsync"/>
	public async Task<bool> WaitToWriteManyAsync(IEnumerable<TEvent> events, CancellationToken ctx = default)
	{
		ctx = ctx == default ? TokenSource.Token : ctx;
		var allWritten = true;
		foreach (var e in events)
		{
			var written = await WaitToWriteAsync(e, ctx).ConfigureAwait(false);
			if (!written)
				allWritten = written;
		}
		return allWritten;
	}

	/// <inheritdoc cref="IBufferedChannel{TEvent}.TryWriteMany"/>
	public bool TryWriteMany(IEnumerable<TEvent> events)
	{
		var allWritten = true;

		foreach (var @event in events)
		{
			var written = TryWrite(@event);
			if (!written)
				allWritten = written;
		}

		return allWritten;
	}

	/// <inheritdoc cref="ChannelWriter{T}.WaitToWriteAsync"/>
	public virtual async Task<bool> WaitToWriteAsync(TEvent item, CancellationToken ctx = default)
	{
		ctx = ctx == default ? TokenSource.Token : ctx;

		if (await WaitToWriteAsync(ctx).ConfigureAwait(false))
		{
			Interlocked.Increment(ref _inflightEvents);
			Interlocked.Increment(ref _pendingItems);
			if (InChannel.Writer.TryWrite(item))
			{
				_metrics?.Published();
				_callbacks.PublishToInboundChannelCallback?.Invoke();
				return true;
			}
			Interlocked.Decrement(ref _inflightEvents);
			ReleasePending(1);
		}

		_metrics?.PublishFailed();
		_callbacks.PublishToInboundChannelFailureCallback?.Invoke();
		return false;
	}

	/// <summary>
	/// Subclasses may override this to yield items from <typeparamref name="TResponse"/> that can be retried.
	/// <para>The default implementation of this simply always returns an empty collection</para>
	/// </summary>
	protected virtual ArraySegment<TEvent> RetryBuffer(TResponse response, ArraySegment<TEvent> currentBuffer, IWriteTrackingBuffer statistics) =>
		EmptyArraySegments<TEvent>.Empty;

	/// <summary>
	/// How long to wait before the next attempt of an export whose retry <paramref name="attempt"/> (starting at 0) just ended.
	/// <para>The default is <see cref="Channels.BufferOptions.ExportBackoffPeriod"/>. A channel overrides it when the destination says how long to wait,
	/// for example with a <c>Retry-After</c> header, and falls back to <c>base.ExportBackoff</c> when it does not.</para>
	/// </summary>
	/// <param name="attempt">The number of attempts that were made before this one, starting at 0.</param>
	/// <param name="response">The response of the attempt that failed, <c>null</c> when it threw.</param>
	protected virtual TimeSpan ExportBackoff(int attempt, TResponse? response) => Options.BufferOptions.ExportBackoffPeriod(attempt);

	private async Task ConsumeOutboundEventsAsync()
	{
		_callbacks.OutboundChannelStartedCallback?.Invoke();

		_taskList = new List<Task>(MaxConcurrency * 2);

		while (await OutChannel.Reader.WaitToReadAsync().ConfigureAwait(false))
		{
			if (_waitForOutboundRead is { IsSet: false })
				_waitForOutboundRead.Signal();
			if (TokenSource.Token.IsCancellationRequested)
				break;
			if (_signal is { IsSet: true })
				break;

			while (OutChannel.Reader.TryRead(out var buffer))
			{
				var items = buffer.GetArraySegment();
				// A cancelled channel ends the loop here, before another export starts. The number of exports that run is limited by the
				// waits on the task list, not by a semaphore: the single loop took one permit and gave it back in the same pass, so it never waited.
				TokenSource.Token.ThrowIfCancellationRequested();
				// An export starts only while fewer than the target run, counting the exports of pull runs: the gate is shared by both fronts.
				// The wait is for the cancellation-free gate on purpose: a buffer that was read is exported, however the channel ends.
				await _gate.EnterAsync().ConfigureAwait(false);
				_taskList.RemoveAll(static task => task.IsCompleted);
				_taskList.Add(ExportBufferOnThreadPoolAsync(items, buffer));
			}
		}
		await Task.WhenAll(_taskList).ConfigureAwait(false);
		// the batches of a spool are exported by their own loop, which ends once the spool has nothing left to lease
#pragma warning disable VSTHRD003 // started by this channel on the thread pool
		if (_spoolTask is not null)
			await _spoolTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003

#if NET8_0_OR_GREATER
		await _exitCancelSource.CancelAsync().ConfigureAwait(false);
#else
		_exitCancelSource.Cancel();
#endif
		_callbacks.OutboundChannelExitedCallback?.Invoke();
	}

	/// <summary>
	/// Starts an export so that it does not run on the outbound loop. An async method runs on its caller until it first waits for
	/// something that is not done yet, and an export serializes its whole batch before it does: started inline, the single outbound
	/// loop serialized every batch itself, one after the other, whatever the export concurrency, and the workers only overlapped while
	/// they waited for the server.
	/// </summary>
	private async Task<int> ExportBufferOnThreadPoolAsync(ArraySegment<TEvent> items, IOutboundBuffer<TEvent> buffer)
	{
		try
		{
			await Task.Yield();
			return await ExportBufferAsync(items, buffer, TokenSource.Token).ConfigureAwait(false);
		}
		finally
		{
			_gate.Exit();
		}
	}

	// What an export did, told to adaptive concurrency; a change of the target it makes is counted.
	private void ObserveExport(bool pushedBack)
	{
		if (_adaptive?.Observe(pushedBack, TimeProvider.GetElapsedTime(_startedAt)) is { } change)
		{
			_metrics?.TargetChanged(change.Before, change.After);
			_gate.TargetChanged();
		}
	}

	// ct is the channel's token for pushed buffers; a pull run adds the token of its caller
	private Task<int> ExportBufferAsync(ArraySegment<TEvent> items, IOutboundBuffer<TEvent> buffer, CancellationToken ct) =>
		ExportBatchAsync(items, buffer, new EventBatchOps(this), ct);

	/// <summary>
	/// What the export loop needs to know about the items of one export, so that one loop, with its retries, backoff, gate, shared slot,
	/// adaptive concurrency and metrics, serves every kind of batch.
	/// </summary>
	private interface IBatchOps<TBatch>
	{
		/// <summary>A batch without items.</summary>
		TBatch None { get; }

		/// <summary>The number of items in <paramref name="batch"/>.</summary>
		int Count(TBatch batch);

		/// <summary>Sends <paramref name="batch"/> once.</summary>
		Task<TResponse> ExportAsync(TBatch batch, CancellationToken ct);

		/// <summary>The part of <paramref name="batch"/> that is tried again, given what the response said.</summary>
		TBatch Retry(TResponse response, TBatch batch, IWriteTrackingBuffer statistics);

		/// <summary>The items of <paramref name="batch"/> ran out of retries.</summary>
		void Exhausted(TBatch batch);

		/// <summary>The items of <paramref name="batch"/> are about to be sent again.</summary>
		void Retrying(TBatch batch);

		/// <summary>The most retries the export of a batch makes, given the number the channel is configured with.</summary>
		int MaxRetries(int configured);

		/// <summary>
		/// The export ended, with <paramref name="remaining"/> still unresolved (an export that was cut short) and <paramref name="exhausted"/> items
		/// given up on. Returns how many of the <paramref name="itemsInBuffer"/> items reached an end and stop being pending.
		/// </summary>
		int Ended(TBatch remaining, int exhausted, int itemsInBuffer);
	}

	/// <summary>The batch of a buffered channel: a segment of events, exported by the channel itself.</summary>
	private readonly struct EventBatchOps(BufferedChannelBase<TChannelOptions, TEvent, TResponse> channel) : IBatchOps<ArraySegment<TEvent>>
	{
		public ArraySegment<TEvent> None => EmptyArraySegments<TEvent>.Empty;

		public int Count(ArraySegment<TEvent> batch) => batch.Count;

		public Task<TResponse> ExportAsync(ArraySegment<TEvent> batch, CancellationToken ct) => channel.ExportAsync(batch, ct);

		public ArraySegment<TEvent> Retry(TResponse response, ArraySegment<TEvent> batch, IWriteTrackingBuffer statistics) =>
			channel.RetryBuffer(response, batch, statistics);

		public void Exhausted(ArraySegment<TEvent> batch) => channel._callbacks.ExportMaxRetriesCallback?.Invoke(batch);

		public void Retrying(ArraySegment<TEvent> batch) => channel._callbacks.ExportRetryCallback?.Invoke(batch);

		public int MaxRetries(int configured) => configured;

		public int Ended(ArraySegment<TEvent> remaining, int exhausted, int itemsInBuffer) => itemsInBuffer;
	}

	private async Task<int> ExportBatchAsync<TBatch, TOps>(
		TBatch items,
		IOutboundBuffer<TEvent> buffer,
		TOps ops,
		CancellationToken ct
	) where TOps : struct, IBatchOps<TBatch>
	{
		var exhausted = 0;
		Interlocked.Increment(ref _inflightExportOperations);
		using var outboundBuffer = buffer;
		var itemsInBuffer = ops.Count(items);
		ExportConcurrencyLimiter.Lease? slot = null;
		try
		{
			// A slot of the limiter this channel shares with others, held until the export is over, however it ends.
			// A wait that is cancelled leaves the items unattempted, which ends them as abandoned.
			if (_exportSlots is not null)
				slot = await _exportSlots.AcquireAsync(ct).ConfigureAwait(false);
			var maxRetries = ops.MaxRetries(Options.BufferOptions.ExportMaxRetries);
			for (var i = 0; i <= maxRetries && ops.Count(items) > 0; i++)
			{
				if (ct.IsCancellationRequested)
					break;
				if (_signal is { IsSet: true })
					break;

				if (i == 0 && outboundBuffer.DurationSinceFirstWrite is { } waited)
					_metrics?.BufferWaited(waited);
				_callbacks.ExportItemsAttemptCallback?.Invoke(i, ops.Count(items));
				TResponse? response = null;
				var threw = false;
				var started = _metrics is null ? 0 : TimeProvider.GetTimestamp();

				// delay if we still have items, and we are not at the end of the max retry cycle
				var atEndOfRetries = i == maxRetries;
				try
				{
					response = await ops.ExportAsync(items, ct).ConfigureAwait(false);
					_metrics?.Exported(ops.Count(items), false, TimeProvider.GetElapsedTime(started));
					_callbacks.ExportResponseCallback?.Invoke(
						response,
						new WriteTrackingBufferEventData
						{
							// the items of this attempt: a retry sends fewer than the buffer held, and counting the buffer again would inflate what was exported
							Count = ops.Count(items),
							DurationSinceFirstWrite = outboundBuffer.DurationSinceFirstWrite,
							EstimatedBytes = outboundBuffer.EstimatedBytes
						}
					);
				}
				catch (Exception e)
				{
					threw = true;
					_metrics?.Exported(ops.Count(items), true, TimeProvider.GetElapsedTime(started));
					ObserveExport(true);
					_callbacks.ExportExceptionCallback?.Invoke(e);
					// An exception is not a response to pick retryable items from. Unless the caller said this one is safe to try again,
					// the items are given up on and reported, instead of being sent again with unknown idempotence or dropped silently.
					if (atEndOfRetries || !Options.BufferOptions.ExportRetryOnException(e))
					{
						exhausted = ops.Count(items);
						ops.Exhausted(items);
						break;
					}
				}

				// An export that threw and was allowed to retry has no response to pick items from, so all of them are tried again.
				items = threw ? items : response == null ? ops.None : ops.Retry(response, items, outboundBuffer);
				// an export that threw was observed where it threw; one that came back is a push back when it asks for items to be tried again
				if (!threw)
					ObserveExport(ops.Count(items) > 0);
				if (ops.Count(items) > 0 && i == 0)
					_callbacks.ExportRetryableCountCallback?.Invoke(ops.Count(items));

				if (ops.Count(items) > 0 && !atEndOfRetries)
				{
					// A batch that sleeps its backoff runs nothing, so it gives up its shared slot, and, when the channel is configured for more than one export at a time, its place in
					// the gate: the batches behind it are not held back for the whole backoff (a failing partial batch held one of two workers for up to
					// 12 seconds and the throughput of the channel fell by 90%). It takes both again before its next attempt. With one worker the gate is
					// kept: the batches then keep their order, and a retry does not let a newer version of a document be overtaken by an older one.
					// (Adaptive concurrency may lower the target to one under push back: that does not give the order back, it was never promised.)
					slot?.Dispose();
					slot = null;
					var releaseGate = MaxConcurrency > 1;
					if (releaseGate)
						_gate.Exit();
					try
					{
						await TimeProvider.DelayAsync(ExportBackoff(i, response), ct).ConfigureAwait(false);
					}
					finally
					{
						// without the token: the caller of this export exits the gate when it ends, however this one ends
						if (releaseGate)
							await _gate.EnterAsync(CancellationToken.None).ConfigureAwait(false);
					}
					if (_exportSlots is not null)
						slot = await _exportSlots.AcquireAsync(ct).ConfigureAwait(false);
					_metrics?.Retried(ops.Count(items));
					ops.Retrying(items);
				}
				// otherwise if retryable items still exist and the user wants to be notified
				else if (ops.Count(items) > 0 && atEndOfRetries)
				{
					exhausted = ops.Count(items);
					ops.Exhausted(items);
				}
			}
		}
		finally
		{
			// however the export ends (a cancelled backoff, a callback that throws) it stops being in flight and signals the waiters
			slot?.Dispose();
			Interlocked.Decrement(ref _inflightExportOperations);
			if (_metrics is { } metrics)
			{
				// Whatever is left of the items when the export ends, and was not given up on, is still waiting for an attempt: the export was cut short,
				// by cancellation or by an exception that is not the export's own. Those items are abandoned.
				// Recorded before they stop being pending, so whoever the drain wakes reads it.
				var abandoned = ops.Count(items) - exhausted;
				metrics.Ended(itemsInBuffer - exhausted - abandoned, exhausted, abandoned);
			}
			ReleasePending(ops.Ended(items, exhausted, itemsInBuffer));
			_callbacks.ExportBufferCallback?.Invoke();
			TrySignal(_signal);
		}
		return exhausted;
	}

	/// <summary>
	/// Signals a countdown event once, unless it already reached zero. Two exports ending together can both see a count of one,
	/// and the second signal throws, so the check and the signal cannot be separate steps.
	/// </summary>
	private static void TrySignal(CountdownEvent? countdown)
	{
		if (countdown is not { IsSet: false })
			return;
		try
		{
			countdown.Signal();
		}
		catch (InvalidOperationException)
		{
			// the other export signalled the last count first
		}
	}

	private static readonly TimeSpan MinimumWake = TimeSpan.FromMilliseconds(1);

	/// <summary>Wakes the inbound reader so a partial buffer is flushed on time. Nothing to do when items are waiting: the reader is awake.</summary>
	private void WakeInboundReader()
	{
		if (InChannel.Reader.CanCount && InChannel.Reader.Count > 0)
			return;
		_ = InChannel.Writer.TryWrite(null);
	}

	private async Task ConsumeInboundEventsAsync(int maxQueuedMessages, TimeSpan maxInterval)
	{
		_callbacks.InboundChannelStartedCallback?.Invoke();

		var reader = InChannel.Reader;

		// A buffer that is not full is flushed once it has waited for maxInterval. The reader sleeps in WaitToReadAsync, so a timer
		// wakes it: armed when a buffer gets its first item, disarmed when the buffer is flushed. One timer for the life of the loop,
		// where each read used to create a Task.Delay and a WhenAny and left the losing timer running until it expired.
		using var flushTimer = TimeProvider.CreateTimer(
			static state => ((BufferedChannelBase<TChannelOptions, TEvent, TResponse>)state!).WakeInboundReader(),
			this,
			Timeout.InfiniteTimeSpan,
			Timeout.InfiniteTimeSpan
		);

		try
		{
			while (true)
			{
				InboundBuffer.MarkWaiting();
				if (!await reader.WaitToReadAsync(TokenSource.Token).ConfigureAwait(false))
					break;

				if (TokenSource.Token.IsCancellationRequested)
					break;
				if (_signal is { IsSet: true })
					break;

				while (InboundBuffer.Count < maxQueuedMessages && reader.TryRead(out var item))
				{
					// the wake-up marker the timer writes
					if (item is null)
						continue;

					InboundBuffer.Add(item);
					Interlocked.Decrement(ref _inflightEvents);

					if (InboundBuffer.DurationSinceFirstWaitToRead >= maxInterval)
						break;
				}
				SignalRoom();

				if (InboundBuffer.ThresholdsHit)
				{
					_ = flushTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
					await FlushBufferAsync().ConfigureAwait(false);
				}
				else if (InboundBuffer.Count > 0)
				{
					// Not due yet: wake for the rest of its lifetime. Armed after every pass that leaves items behind, and not only
					// for the first item, because the timer can fire a hair before the buffer is strictly older than its lifetime,
					// and a timer that is spent then would leave the buffer waiting for the next write.
					var rest = InboundBuffer.TimeUntilFlush;
					_ = flushTimer.Change(rest < MinimumWake ? MinimumWake : rest, Timeout.InfiniteTimeSpan);
				}
			}
		}
		catch (OperationCanceledException)
		{
			// the channel was cancelled: what is in the buffer is flushed below, as when the loop ends any other way
		}
		catch (Exception)
		{
			// The inbound channel was completed with an error (TryComplete(error)): nothing more will ever arrive, which ends the loop
			// like a plain completion. Reading on from a reader that throws at once would spin forever.
		}

		// It's possible to break out of the above while loop before a threshold was met to flush the buffer.
		// This ensures we flush if there are any items left in the inbound buffer.
		if (InboundBuffer.Count > 0)
			await FlushBufferAsync().ConfigureAwait(false);

		if (_spool is not null)
		{
			await Task.WhenAll(_directExports).ConfigureAwait(false);
			_spool.CompleteAdding();
		}
		OutChannel.Writer.TryComplete();

		async Task FlushBufferAsync()
		{
			if (_spool is not null)
			{
				await FlushToSpoolAsync().ConfigureAwait(false);
				return;
			}
			var outboundBuffer = new OutboundBuffer<TEvent>(InboundBuffer);

			if (await PublishAsync(outboundBuffer).ConfigureAwait(false))
				_callbacks.PublishToOutboundChannelCallback?.Invoke();
			else
				_callbacks.PublishToOutboundChannelFailureCallback?.Invoke();
		}
	}

	private ValueTask<bool> PublishAsync(IOutboundBuffer<TEvent> buffer)
	{
		async Task<bool> AsyncSlowPathAsync(IOutboundBuffer<TEvent> b)
		{
			var maxRetries = Options.BufferOptions.ExportMaxRetries;
			for (var i = 0; i <= maxRetries; i++)
				while (await OutChannel.Writer.WaitToWriteAsync().ConfigureAwait(false))
					if (OutChannel.Writer.TryWrite(b))
						return true;

			return false;
		}

		return OutChannel.Writer.TryWrite(buffer) ? new ValueTask<bool>(true) : new ValueTask<bool>(AsyncSlowPathAsync(buffer));
	}

	/// <summary>
	/// Pulls <paramref name="source"/> to exhaustion, batches it by <see cref="BatchExportSize"/> and exports every batch
	/// with the same retry and callback machinery used for pushed events. The returned task completes when every batch settled.
	/// <para>This bypasses the inbound buffer: it starts no threads, never touches <see cref="InflightEvents"/>, never
	/// completes the channel and can be called repeatedly and alongside <see cref="TryWrite"/>.</para>
	/// </summary>
	/// <param name="source">The finite sequence to export.</param>
	/// <param name="maxConcurrency">Maximum batches in flight, defaults to <see cref="MaxConcurrency"/>. Use <c>1</c> to preserve order.</param>
	/// <param name="ctx">Cancels reading, batches already in flight are awaited.</param>
	public Task<IngestAllResult> IngestAllAsync(IEnumerable<TEvent> source, int? maxConcurrency = null, CancellationToken ctx = default) =>
		IngestAllAsync(source, maxConcurrency, onProgress: null, ctx);

	/// <inheritdoc cref="IngestAllAsync(IEnumerable{TEvent},int?,CancellationToken)"/>
	/// <param name="source">The finite sequence to export.</param>
	/// <param name="maxConcurrency">Maximum batches in flight, defaults to <see cref="MaxConcurrency"/>. Use <c>1</c> to preserve order.</param>
	/// <param name="onProgress">Called after every batch settled, one call at a time. Items still failing are counted in <see cref="IngestProgress.Failed"/>.</param>
	/// <param name="ctx">Cancels reading and the exports in flight.</param>
	public async Task<IngestAllResult> IngestAllAsync(
		IEnumerable<TEvent> source,
		int? maxConcurrency,
		Action<IngestProgress>? onProgress,
		CancellationToken ctx = default
	)
	{
		// the exports of the run stop when the caller cancels as well as when the channel is cancelled
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(TokenSource.Token, ctx);
		var pull = NewPull(maxConcurrency, onProgress, linked.Token);
		await pull.Pump.RunAsync(source, ctx).ConfigureAwait(false);
		return pull.Result();
	}

	/// <inheritdoc cref="IngestAllAsync(IEnumerable{TEvent},int?,CancellationToken)"/>
	/// <remarks>A partial batch is exported once it is older than <see cref="Channels.BufferOptions.OutboundBufferMaxLifetime"/>, also while waiting on a slow source.</remarks>
	public Task<IngestAllResult> IngestAllAsync(IAsyncEnumerable<TEvent> source, int? maxConcurrency = null, CancellationToken ctx = default) =>
		IngestAllAsync(source, maxConcurrency, onProgress: null, ctx);

	/// <inheritdoc cref="IngestAllAsync(IEnumerable{TEvent},int?,Action{IngestProgress},CancellationToken)"/>
	public async Task<IngestAllResult> IngestAllAsync(
		IAsyncEnumerable<TEvent> source,
		int? maxConcurrency,
		Action<IngestProgress>? onProgress,
		CancellationToken ctx = default
	)
	{
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(TokenSource.Token, ctx);
		var pull = NewPull(maxConcurrency, onProgress, linked.Token);
		await pull.Pump.RunAsync(source, ctx).ConfigureAwait(false);
		return pull.Result();
	}

	/// <summary>
	/// <see cref="IngestAllAsync(IEnumerable{TEvent},int?,Action{IngestProgress},CancellationToken)"/> as a stream: one <see cref="IngestProgress"/>
	/// after every batch settled, the last one is the end state, equal to the <see cref="IngestAllResult"/> the other method returns.
	/// The run starts when enumeration starts. Stopping enumeration, or cancelling <paramref name="ctx"/>, cancels it; a fault is thrown
	/// once the updates before it have been read.
	/// </summary>
	/// <param name="source">The finite sequence to export.</param>
	/// <param name="maxConcurrency">Maximum batches in flight, defaults to <see cref="MaxConcurrency"/>.</param>
	/// <param name="ctx">Cancels the run.</param>
	public IAsyncEnumerable<IngestProgress> IngestAllProgressAsync(IEnumerable<TEvent> source, int? maxConcurrency = null, CancellationToken ctx = default) =>
		UpdateStream.RunAsync<IngestProgress>(
			async (report, ct) => Final(await IngestAllAsync(source, maxConcurrency, p => report(p), ct).ConfigureAwait(false)),
			ctx
		);

	/// <inheritdoc cref="IngestAllProgressAsync(IEnumerable{TEvent},int?,CancellationToken)"/>
	public IAsyncEnumerable<IngestProgress> IngestAllProgressAsync(
		IAsyncEnumerable<TEvent> source,
		int? maxConcurrency = null,
		CancellationToken ctx = default
	) =>
		UpdateStream.RunAsync<IngestProgress>(
			async (report, ct) => Final(await IngestAllAsync(source, maxConcurrency, p => report(p), ct).ConfigureAwait(false)),
			ctx
		);

	private static IngestProgress Final(IngestAllResult r) => new(r.Read, r.Batches, r.Batches, r.Read, r.RetriesExhausted);

	// injectable so tests can prove every pulled batch array is returned
	internal ArrayPool<TEvent> PullPool { get; set; } = ArrayPool<TEvent>.Shared;

	private PullState NewPull(int? maxConcurrency, Action<IngestProgress>? onProgress, CancellationToken exportToken) =>
		new(this, maxConcurrency, onProgress, exportToken);

	/// <summary>One <c>IngestAllAsync</c> call: the pump, and what the exports of its batches add up to.</summary>
	private sealed class PullState
	{
		private readonly BufferedChannelBase<TChannelOptions, TEvent, TResponse> _channel;
		private readonly CancellationToken _exportToken;
		private readonly Action<IngestProgress>? _onProgress;
		private long _exhausted;

		public PullState(
			BufferedChannelBase<TChannelOptions, TEvent, TResponse> channel,
			int? maxConcurrency,
			Action<IngestProgress>? onProgress,
			CancellationToken exportToken
		)
		{
			_channel = channel;
			_onProgress = onProgress;
			_exportToken = exportToken;
			var concurrency = Math.Max(1, maxConcurrency ?? channel.MaxConcurrency);
			Pump = new BatchPump<TEvent, int>(
				channel.PullPool,
				Math.Max(1, channel.BatchExportSize),
				() => concurrency,
				channel.TimeProvider,
				channel.Options.BufferOptions.OutboundBufferMaxLifetime,
				ExportAsync,
				Settled,
				// the gate of the channel, which the push loop and other pull runs share and which follows the target adaptive concurrency sets.
				// It does not take the token: a batch that was read is exported (or ends as abandoned under a cancelled token), so its
				// pending items always come back.
				admit: () => channel._gate.EnterAsync()
			);
		}

		public BatchPump<TEvent, int> Pump { get; }

		// one at a time: the pump reaps serially
		private void Settled(PumpBatch<TEvent> batch, int exhausted)
		{
			_exhausted += exhausted;
			_onProgress?.Invoke(new IngestProgress(Pump.Read, Pump.Batches, Pump.BatchesSettled, Pump.ItemsSettled, _exhausted));
		}

		public IngestAllResult Result() => new(Pump.Read, Pump.Batches, _exhausted);

		private async Task<int> ExportAsync(PumpBatch<TEvent> batch)
		{
			try
			{
				// the buffer gives the array back when the export ends, so the pump lets go of it
				var buffer = new PullBuffer<TEvent>(batch.Items, batch.Count, batch.Age, _channel.PullPool);
				batch.Detach();
				// the export gives these items back when it ends, so they are counted pending first: without it the count of a channel that
				// was pulled from goes negative and a pushed event can never bring it back to zero, the drain would not settle
				_channel.HoldPending(batch.Count);
				// off the thread that reads the source: an export serializes its whole batch before it first waits, so started inline it
				// would serialize every batch on the reader, one after the other (the push loop does the same, see ExportBufferOnThreadPoolAsync)
				await Task.Yield();
				return await _channel.ExportBufferAsync(buffer.GetArraySegment(), buffer, _exportToken).ConfigureAwait(false);
			}
			finally
			{
				_channel._gate.Exit();
			}
		}
	}

	/// <inheritdoc cref="object.ToString"/>>
	public override string ToString()
	{
		if (DiagnosticsListener == null)
			return base.ToString() ?? string.Empty;
		var sb = new StringBuilder();
		sb.AppendLine(DiagnosticsListener.ToString());
		sb.AppendLine(((FormattableString)$"{nameof(InflightEvents)}: {InflightEvents:N0}").ToString(CultureInfo.CurrentCulture));
		sb.AppendLine(
			((FormattableString)$"{nameof(BufferOptions.InboundBufferMaxSize)}: {BufferOptions.InboundBufferMaxSize:N0}").ToString(CultureInfo.CurrentCulture)
		);
		sb.AppendLine(((FormattableString)$"{nameof(InflightExportOperations)}: {InflightExportOperations:N0}").ToString(CultureInfo.CurrentCulture));
		sb.AppendLine(((FormattableString)$"{nameof(BatchExportSize)}: {BatchExportSize:N0}").ToString(CultureInfo.CurrentCulture));
		sb.AppendLine(((FormattableString)$"{nameof(DrainSize)}: {DrainSize:N0}").ToString(CultureInfo.CurrentCulture));
		sb.AppendLine(((FormattableString)$"{nameof(MaxConcurrency)}: {MaxConcurrency:N0}").ToString(CultureInfo.CurrentCulture));
		sb.AppendLine(((FormattableString)$"{nameof(ExportTasks)}: {ExportTasks:N0}").ToString(CultureInfo.CurrentCulture));
		return sb.ToString();
	}

	/// <summary>
	/// Ends the channel. This is not a flush: items that were accepted and had not reached an end are lost, and
	/// the <c>ItemsAbandonedCallback</c> of the options says how many. Drain first with <see cref="WaitForDrainAsync"/>.
	/// <para>Waits up to one backoff period (the second of <see cref="Channels.BufferOptions.ExportBackoffPeriod"/>) for the exports that run
	/// to end, on the calling thread: dispose from a thread that may block.</para>
	/// </summary>
	public virtual void Dispose()
	{
		// once: a second call, or a call from a finalizer, finds the channel disposed already
		ChannelPhase before;
		lock (_startLock)
			before = (ChannelPhase)Interlocked.Exchange(ref _phase, (int)ChannelPhase.Disposed);
		if (before == ChannelPhase.Disposed)
			return;
		// a waiter for the drain is told it did not happen, unless it did
		_ = _drained.TrySetResult(before == ChannelPhase.Drained);

		try
		{
			// Mark inchannel completed to flush buffer and end task, signaling the end to the out channel
			InChannel.Writer.TryComplete();
			// Wait a reasonable duration for the out channel to complete before disposing the rest
			if (_outTask is not null && !_exitCancelSource.IsCancellationRequested)
			{
				// Allow one retry before we exit
				var maxWaitForComplete = Options.BufferOptions.ExportBackoffPeriod(1);
				_exitCancelSource.Token.WaitHandle.WaitOne(maxWaitForComplete);
			}
			_exitCancelSource.Dispose();
			InboundBuffer.Dispose();
			TokenSource.Cancel();
			TokenSource.Dispose();
		}
		catch
		{
			// ignored
		}
		// Items that did not reach an end when the channel went away are lost: say how many, once, to whoever listens.
		// Read after the exports were cancelled, before anything else can end them.
		// With a spool the items that reached it are not lost: they are exported after a restart, so they are not abandoned.
		var abandoned = before == ChannelPhase.Drained ? 0 : Math.Max(0, Interlocked.Read(ref _pendingItems) - Interlocked.Read(ref _persistedItems));
		if (abandoned > 0)
		{
			try
			{
				_callbacks.ItemsAbandonedCallback?.Invoke(abandoned);
			}
			catch
			{
				// a callback that throws must not keep a channel from being disposed
			}
		}
		CloseSpool();
		_metrics?.Dispose();
		_exportSlots?.Dispose();
		try
		{
			_inTask?.Dispose();
		}
		catch
		{
			// ignored
		}
		try
		{
			_outTask?.Dispose();
		}
		catch
		{
			// ignored
		}
	}
}

/// <summary>The life of a buffered channel: it accepts items until completed, finishes the ones it accepted, then is done.</summary>
internal enum ChannelPhase
{
	/// <summary>Nothing was written yet and no thread runs.</summary>
	NotStarted,
	/// <summary>Accepting items.</summary>
	Running,
	/// <summary>No more items are accepted; the ones that were are still on their way through the buffers and exports.</summary>
	Completing,
	/// <summary>Every accepted item reached an end.</summary>
	Drained,
	/// <summary>Disposed. Terminal.</summary>
	Disposed
}
