// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Tests.Cluster.SyncDriver;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>
/// Fail every request of a run in turn, in each of the ways a request can fail, and require that the next run, with nothing failing,
/// leaves the cluster as if the failed one had not happened. A run may fail or even appear to succeed (see the known bugs): what it may
/// not do is leave the cluster in a state the next run cannot repair.
/// </summary>
public class FaultSweepTests
{
	public static IEnumerable<Func<ModelFault>> FaultKinds()
	{
		yield return () => new ModelFault.Status(500);
		yield return () => new ModelFault.Throws();
		yield return () => new ModelFault.LostAnswer();
	}

	/// <summary>The requests of a second run that fails nowhere: what the sweep fails one by one.</summary>
	private static async Task<ModelRequest[]> RequestsOfCleanSecondRunAsync(SyncKind kind)
	{
		var c = new ModelCluster();
		var d = new SyncDriver(c, kind);
		await d.RunAsync(Docs("a", "b", "c"));
		var run = await d.RunAsync(Docs("b", "c", "d"));
		return c.Requests.Skip(run.RequestsBefore).Take(run.RequestsAfter - run.RequestsBefore).ToArray();
	}

	[Test]
	[Arguments(SyncKind.Incremental)]
	[Arguments(SyncKind.Delta)]
	public async Task AFailureOfAnyRequestOfARunIsRepairedByTheNextRun(SyncKind kind)
	{
		var clean = await RequestsOfCleanSecondRunAsync(kind);
		var length = clean.Length;
		var swept = 0;
		foreach (var fault in FaultKinds())
			for (var k = 0; k < length; k++)
			{
				// KNOWN BUG A9, below: a delta takes an error answer to a probe of what exists (the alias, its template, the index behind it) for "none"
				if (kind == SyncKind.Delta && (clean[k].Method == "HEAD" || clean[k].Path.StartsWith("_cat/aliases", StringComparison.Ordinal) || clean[k].Path.StartsWith("_index_template", StringComparison.Ordinal))) continue;
				var cluster = new ModelCluster();
				var d = new SyncDriver(cluster, kind);
				await d.RunAsync(Docs("a", "b", "c"));
				var first = cluster.Requests.Count;
				var target = first + k;
				var kindOfFault = fault();
				cluster.Faults = r => r.Seq == target ? kindOfFault : null;
				var because = $"{kind}, {kindOfFault} on request {k} of the second run";

				try { await d.RunAsync(Docs("b", "c", "d")); }
				catch (Exception) { /* a failed run may throw, that is what is wanted from it */ }
				cluster.Faults = null;
				swept++;

				var retry = await d.RunAsync(Docs("b", "c", "d"));

				retry.Completed.Should().BeTrue(because);
				// an incremental run leaves what it sent, a delta run adds to what is there
				var expected = kind == SyncKind.Incremental ? new[] { "b", "c", "d" } : ["a", "b", "c", "d"];
				d.Content(PrimaryRead).Keys.Should().Equal(expected, because);
				d.Content(SecondaryRead).Keys.Should().Contain(["b", "c", "d"], because);
				cluster.IndicesOf(PrimaryRead).Should().HaveCount(1, because);
				cluster.IndicesOf(SecondaryRead).Should().HaveCount(1, because);
			}
		swept.Should().BeGreaterThan(length, "every request is failed in every way");
	}

	[Test]
	public async Task AFailedExistenceProbeDoesNotMakeADeltaForgetTheDocumentsItDoesNotSend() =>
		await KnownBug.Expect("A9", "an error answer to the HEAD or the _cat/aliases of the write alias reads as 'does not exist', so no backfill happens and the new index is read from", async () =>
		{
			var c = new ModelCluster();
			var d = new SyncDriver(c, SyncKind.Delta);
			await d.RunAsync(Docs("a", "b", "c"));
			var probe = c.Requests.Count + 4; // the HEAD of the primary write alias, when the run reuses nothing it did not make itself
			c.Faults = r => r.Seq == probe && r.Method == "HEAD" ? new ModelFault.Status(500) : null;
			try { await d.RunAsync(Docs("b", "c", "d")); } catch (Exception) { /* failing is fine */ }
			c.Faults = null;

			await d.RunAsync(Docs("b", "c", "d"));

			d.Content(PrimaryRead).Keys.Should().Equal("a", "b", "c", "d");
		});
}
