// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels.Diagnostics;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>The default <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}.MaxConcurrency"/>, as <c>push-model.md</c> and <c>complexity-findings.md</c> state it.</summary>
public class DefaultConcurrencyProperties
{
	/// <summary>
	/// The default comes from the buffer sizes and a ceiling of 128, and from nothing else: not from the processor count of the machine. An explicit
	/// <c>ExportMaxConcurrency</c> is taken as it is.
	/// </summary>
	[Test]
	public void TheDefaultFollowsTheBufferSizesUpToTheCeilingAndNeverTheProcessorCount()
	{
		Gen.Select(Gen.Int[1, 2_000_000], Gen.Int[1, 100_000], Gen.Bool, Gen.Int[1, 400]).Sample(x =>
		{
			var (inbound, outbound, useExplicit, explicitValue) = x;
			int? explicitConcurrency = useExplicit ? explicitValue : null;
			var options = new BufferOptions { InboundBufferMaxSize = inbound, OutboundBufferMaxSize = outbound, ExportMaxConcurrency = explicitConcurrency };
			using var channel = new NoopBufferedChannel(options);

			var calculated = (int)Math.Ceiling(Math.Max(inbound, outbound) / (double)outbound);
			var expected = explicitConcurrency ?? Math.Min(calculated, 128);
			channel.MaxConcurrency.Should().Be(expected);
			channel.ExportConcurrencyTarget.Should().Be(expected, "adaptive concurrency starts at the ceiling");
		}, iter: 500);
	}

	/// <summary>Adaptive concurrency is on unless it is turned off, and a channel that is not turned off starts with the full default.</summary>
	[Test]
	public void AdaptiveConcurrencyIsOnByDefaultAndCanBeTurnedOff()
	{
		new BufferOptions().AdaptiveConcurrency.Should().NotBeNull();
		using var off = new NoopBufferedChannel(new BufferOptions { AdaptiveConcurrency = null, ExportMaxConcurrency = 8 });
		off.ExportConcurrencyTarget.Should().Be(8);
	}
}
