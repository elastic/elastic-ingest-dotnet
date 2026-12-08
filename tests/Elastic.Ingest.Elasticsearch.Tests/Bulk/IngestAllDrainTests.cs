// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch.Indices;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

public class IngestAllDrainTests
{
	/// <summary>
	/// Pulled batches are exported through the same path as pushed ones, which gives their items back when the export ends. They have to
	/// be counted first, or the pending count goes below zero and a document pushed afterwards can never bring it back to zero.
	/// </summary>
	[Test]
	public async Task TheDrainSettlesForAPushAfterAPull()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		// the inbound reader runs its own timers on real threads, nothing here asserts how long anything takes
		using var channel = new IngestChannel<TestDocument>(new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>("my-index"))
		{
			BootstrapMethod = BootstrapMethod.None,
			
			BufferOptions = new BufferOptions { OutboundBufferMaxSize = 5, OutboundBufferMaxLifetime = TimeSpan.FromMilliseconds(50) }
		});

		_ = await channel.IngestAllAsync(Enumerable.Range(0, 12).Select(i => new TestDocument { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i) }));
		channel.TryWrite(new TestDocument()).Should().BeTrue();

		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("every document, pulled or pushed, was exported");
		t.Requests.Sum(r => r.Lines.Length / 2).Should().Be(13);
	}
}
