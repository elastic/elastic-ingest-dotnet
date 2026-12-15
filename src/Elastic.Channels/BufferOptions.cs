// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Elastic.Channels.Spool;
using System.Threading;
using System.Threading.Channels;

namespace Elastic.Channels;

/// <summary>
/// Controls how data should be buffered in <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}"/> implementations
/// </summary>
public class BufferOptions
{
	/// <summary>
	/// The maximum number of in flight instances that can be queued in memory. If this threshold is reached, events will be dropped
	/// <para>Defaults to <c>100_000</c></para>
	/// </summary>
	public int InboundBufferMaxSize { get; set; } = 100_000;

	/// <summary>
	/// The maximum size to export to <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}.ExportAsync"/> at once.
	/// <para>Defaults to <c>1_000</c></para>
	/// </summary>
	public int OutboundBufferMaxSize { get; set; } = 1_000;

#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
	/// <summary>
	/// Optional byte budget for a single outbound batch. When set, <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}.ExportAsync"/>
	/// slices the buffer into multiple sub-batch requests so that each request body stays under this limit.
	/// Item count and lifetime flushing still apply; whichever threshold fires first flushes the batch.
	/// <para>For Elasticsearch channels the byte measurement uses the library's own NDJSON serialization path —
	/// each event is serialized exactly once. Bytes live only for the duration of the export call (≤ this value
	/// per concurrent export task).</para>
	/// <para>Requires netstandard2.1 / net8.0 or later. Not available on netstandard2.0.</para>
	/// <para>Defaults to <c>null</c> (disabled).</para>
	/// </summary>
	public long? OutboundBufferMaxBytes { get; set; }
#endif

	/// <summary>
	/// An outbox that keeps batches on disk (or anywhere else it likes) until every record of them reached an end, so that a crash, or a
	/// destination that is down for longer than the retries, does not lose them. <c>null</c> (the default) keeps events in memory only.
	/// <para>The channel has to support records, and throws when it is created if it does not. See <c>Elastic.Channels.DiskSpooling</c>.</para>
	/// </summary>
	public IChannelSpool? Spool { get; set; }

	private TimeSpan _outboundBufferMaxLifetime = TimeSpan.FromSeconds(5);
	private readonly TimeSpan _outboundBufferMinLifetime = TimeSpan.FromSeconds(1);


	/// <summary>
	/// The maximum lifetime of a buffer to export to <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}.ExportAsync"/>.
	/// If a buffer is older then the configured <see cref="OutboundBufferMaxLifetime"/> it will be flushed to
	/// <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}.ExportAsync"/> regardless of it's current size
	/// <para>Defaults to <c>5 seconds</c></para>
	/// <para>Any value less than <c>1 second</c> will be rounded back up to <c>1 second</c></para>
	/// </summary>
	public TimeSpan OutboundBufferMaxLifetime
	{
		get => _outboundBufferMaxLifetime;
		set => _outboundBufferMaxLifetime = value >= _outboundBufferMinLifetime ? value : _outboundBufferMaxLifetime;
	}

	/// <summary>
	/// The maximum number of exports that run at the same time.
	/// <para>Defaults to the lesser of:</para>
	/// <list type="bullet">
	///		<item><see cref="InboundBufferMaxSize"/>/<see cref="OutboundBufferMaxSize"/></item>
	///		<item>OR <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}.DefaultMaxExportConcurrency"/> (128)</item>
	/// </list>
	/// <para>An export holds its slot for the whole request, including the wait for the server, so a slow or distant cluster may take more than this to be kept busy. Increase it to export more at once.</para>
	/// </summary>
	public int? ExportMaxConcurrency { get; set; }

	/// <summary>
	/// A limit on the exports that run at the same time across several channels, shared through one <see cref="ExportConcurrencyLimiter"/>.
	/// <para>A channel takes a slot for the whole of an export, on top of its own <see cref="ExportMaxConcurrency"/>, which still limits it alone.
	/// <c>null</c>, the default, shares nothing.</para>
	/// </summary>
	public ExportConcurrencyLimiter? SharedExportLimiter { get; set; }

	/// <summary>
	/// The slots of <see cref="SharedExportLimiter"/> kept free for this channel while it holds fewer. Defaults to <c>1</c>, so a channel is never
	/// starved by the others. The guarantees of all channels together must not be more than the limiter's total.
	/// </summary>
	public int ExportGuaranteedSlots { get; set; } = 1;

	/// <summary>
	/// Lowers the number of concurrent exports while the server pushes back and raises it again when it stops, between
	/// <see cref="AdaptiveConcurrency.Min"/> and the concurrency of the channel. Set it to <c>null</c> to keep the concurrency fixed. On by default: the concurrency only goes down while exports push back.
	/// </summary>
	public AdaptiveConcurrency? AdaptiveConcurrency { get; set; } = new();

	/// <summary>
	/// The times to retry an export if <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}.RetryBuffer"/> yields items to retry.
	/// <para>Whether or not items are selected for retrying depends on the actual channel implementation</para>
	/// <see cref="ExportBackoffPeriod"/> to implement a backoff period of your choosing.
	/// <para>Defaults to <c>3</c>, when <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}.RetryBuffer"/> yields any items</para>
	/// </summary>
	public int ExportMaxRetries { get; set; } = 3;


	/// <summary>
	/// A function to calculate the backoff period, gets passed the number of retries attempted starting at 0.
	/// By default backs off in increments of 2 seconds.
	/// </summary>
	public Func<int, TimeSpan> ExportBackoffPeriod { get; set; } = (i) => TimeSpan.FromSeconds(2 * (i + 1));

	/// <summary>
	/// Decides whether an export that threw is tried again. Called with the exception, defaults to never.
	/// <para>
	/// An exception that escapes <c>ExportAsync</c> is not a response the server gave: it is an unexpected failure, a cancellation or
	/// a document that cannot be serialized. Trying again repeats a deterministic failure, and for documents without an id
	/// a request that did reach the server can be indexed twice. So the items are given up on instead, reported through
	/// <c>ExportExceptionCallback</c> and
	/// <c>ExportMaxRetriesCallback</c>, and the caller decides what to do with them.
	/// Return <c>true</c> for the exceptions that are safe to retry for your data, up to <see cref="ExportMaxRetries"/> times.
	/// </para>
	/// </summary>
	public Func<Exception, bool> ExportRetryOnException { get; set; } = static _ => false;

	/// <summary>
	/// The clock the channel runs on: how long a buffer has waited, the timer that flushes a partial buffer, the backoff between retries
	/// and the waits of <c>WaitToWriteAsync</c> and <c>WaitForDrainAsync</c>. Defaults to <see cref="System.TimeProvider.System"/>.
	/// <para>Pass a <c>FakeTimeProvider</c> in a test and time moves when the test says so.</para>
	/// </summary>
	public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

	/// <summary>
	/// Allows you to inject a <see cref="CountdownEvent"/> to wait for N number of buffers to flush.
	/// </summary>
	public CountdownEvent? WaitHandle { get; set; }

	/// <summary>
	/// <inheritdoc cref="BoundedChannelFullMode" path="summary" />
	/// <para>Defaults to <see cref="BoundedChannelFullMode.Wait"/>, this will use more memory as overproducing will need to wait to enqueue data</para>
	/// <para>Use <see cref="BoundedChannelFullMode.DropWrite"/> to minimize memory consumption at the expense of more  likely to drop data</para>
	/// <para>You might need to tweak <see cref="InboundBufferMaxSize"/> and <see cref="OutboundBufferMaxSize"/> to ensure sufficient allocations are available </para>
	/// <para>The defaults for both <see cref="InboundBufferMaxSize"/> adn <see cref="OutboundBufferMaxSize"/> are quite liberal already though.</para>
	/// </summary>
	public BoundedChannelFullMode BoundedChannelFullMode { get; set; } = BoundedChannelFullMode.Wait;
}
