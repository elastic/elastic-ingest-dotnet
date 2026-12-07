// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Tests.Cluster.SyncDriver;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>One generated run of a sync: the documents it sends and the schema variant each side is indexed with.</summary>
/// <param name="Docs">Content per document id of the pool, <c>null</c> for a document the run does not send</param>
/// <param name="PrimaryVariant">0 is the base schema, 1 adds a field: another template hash</param>
/// <param name="SecondaryVariant">As <paramref name="PrimaryVariant"/>, for the secondary</param>
/// <param name="Silent">Starts with <see cref="BootstrapMethod.Silent"/> instead of <see cref="BootstrapMethod.Failure"/>: on a healthy cluster that changes nothing</param>
public sealed record GeneratedRun(string?[] Docs, int PrimaryVariant, int SecondaryVariant, bool Silent = false)
{
	public const int Pool = 6;

	public (string Id, string Content)[] Sent => Docs.Select((c, i) => (Id: "d" + i, Content: c)).Where(d => d.Content is not null).Select(d => (d.Id, d.Content!)).ToArray();

	public override string ToString() =>
		$"[{string.Join(" ", Docs.Select((c, i) => c is null ? "-" : $"d{i}={c}"))}] primary=v{PrimaryVariant} secondary=v{SecondaryVariant}{(Silent ? " silent" : "")}";
}

/// <summary>
/// What a sync run leaves in the cluster, as a pure function of the runs before it: the reference the real orchestrators are held to. It is
/// the contract in the documentation, except where a defect makes the orchestrator do something else, and those places say which.
/// </summary>
public sealed class SyncReference(SyncKind kind)
{
	private readonly SortedDictionary<string, string> _primary = new(StringComparer.Ordinal);
	private readonly SortedDictionary<string, string> _secondary = new(StringComparer.Ordinal);
	private int? _lastPrimaryVariant;
	private int? _lastSecondaryVariant;

	public SortedDictionary<string, string> Primary => _primary;

	public SortedDictionary<string, string> Secondary => _secondary;

	public record Expected(bool PrimaryRolledOver, bool SecondaryRolledOver, IngestSyncStrategy Strategy);

	public Expected Step(GeneratedRun run)
	{
		var first = _lastPrimaryVariant is null;
		var primaryRolled = first || run.PrimaryVariant != _lastPrimaryVariant;
		var secondaryRolled = first || run.SecondaryVariant != _lastSecondaryVariant;
		// the secondary is reindexed when it exists and its template did not change, and written directly when it has to be built
		var strategy = !first && !secondaryRolled ? IngestSyncStrategy.Reindex : IngestSyncStrategy.Multiplex;
		var sent = run.Sent.ToDictionary(d => d.Id, d => d.Content);

		if (kind == SyncKind.Incremental)
		{
			// a snapshot: what the run did not send is gone from both
			_primary.Clear();
			_secondary.Clear();
			foreach (var (id, content) in sent) { _primary[id] = content; _secondary[id] = content; }
		}
		else
		{
			// a delta only adds and updates: nothing is reaped, and a side that changed schema is first filled from the index it replaces
			foreach (var (id, content) in sent) { _primary[id] = content; _secondary[id] = content; }
		}

		_lastPrimaryVariant = run.PrimaryVariant;
		_lastSecondaryVariant = run.SecondaryVariant;
		return new Expected(primaryRolled, secondaryRolled, strategy);
	}
}

/// <summary>
/// The sync orchestrators against the model cluster, over generated sequences of runs: documents come and go and the schema changes, and after
/// every run the cluster holds what <see cref="SyncReference"/> says. A failure prints the seed, and CsCheck shrinks the sequence.
/// </summary>
public class SyncScenarioProperties
{
	private static readonly Gen<GeneratedRun> Run =
		Gen.Select(Gen.Int[0, 2].Array[GeneratedRun.Pool], Gen.Int[0, 1], Gen.Int[0, 1], Gen.Bool)
			.Where(x => x.Item1.Any(d => d > 0))
			.Select(x => new GeneratedRun(x.Item1.Select(d => d switch { 1 => "x", 2 => "y", _ => (string?)null }).ToArray(), x.Item2, x.Item3, x.Item4));

	private static ElasticsearchTypeContextPair Contexts(GeneratedRun run) =>
		new(SyncDriver.Primary(run.PrimaryVariant == 1 ? ["added"] : null), SyncDriver.Secondary(run.SecondaryVariant == 1 ? ["added"] : null));

	private sealed record ElasticsearchTypeContextPair(Elastic.Mapping.ElasticsearchTypeContext Primary, Elastic.Mapping.ElasticsearchTypeContext Secondary);

	private static async Task CheckAsync(SyncKind kind, List<GeneratedRun> runs)
	{
		// when each document of the primary was last written: a document that hashes the same as the stored one is not written again
		var written = new Dictionary<string, (string Content, DateTimeOffset At)>();
		var cluster = new ModelCluster();
		var driver = new SyncDriver(cluster, kind);
		var reference = new SyncReference(kind);

		for (var i = 0; i < runs.Count; i++)
		{
			var run = runs[i];
			var where = $"after run {i + 1} of {string.Join(" ; ", runs.Take(i + 1))}";
			var expected = reference.Step(run);
			var contexts = Contexts(run);
			var batch = driver.NextBatch;

			var outcome = await driver.RunAsync(run.Sent, contexts.Primary, contexts.Secondary, method: run.Silent ? BootstrapMethod.Silent : BootstrapMethod.Failure);

			outcome.Completed.Should().BeTrue(where);
			outcome.Strategy.Should().Be(expected.Strategy, where);
			outcome.PrimaryRolledOver.Should().Be(expected.PrimaryRolledOver, where);
			outcome.SecondaryRolledOver.Should().Be(expected.SecondaryRolledOver, where);
			driver.Content(PrimaryRead).Should().Equal(reference.Primary, $"the primary holds the wrong documents {where}");
			driver.Content(SecondaryRead).Should().Equal(reference.Secondary, $"the secondary holds the wrong documents {where}");
			cluster.IndicesOf(PrimaryRead).Should().HaveCount(1, $"the primary read alias must point at exactly one index {where}");
			cluster.IndicesOf(SecondaryRead).Should().HaveCount(1, $"the secondary read alias must point at exactly one index {where}");
			cluster.IndicesOf(outcome.PrimaryWriteAlias).Should().Equal(cluster.IndicesOf(PrimaryRead), $"the write and read alias of the primary differ {where}");
			cluster.IndicesOf(outcome.SecondaryWriteAlias).Should().Equal(cluster.IndicesOf(SecondaryRead), $"the write and read alias of the secondary differ {where}");

			if (kind == SyncKind.Incremental)
			{
				var sent = run.Sent.ToDictionary(d => d.Id, d => d.Content);
				foreach (var id in written.Keys.Where(k => !sent.ContainsKey(k)).ToArray()) written.Remove(id);
				foreach (var (id, content) in sent)
					if (expected.PrimaryRolledOver || !written.TryGetValue(id, out var prev) || prev.Content != content)
						written[id] = (content, batch);
				var stored = cluster.DocsOf(PrimaryRead);
				foreach (var (id, w) in written)
					stored[id]["last_updated"]!.GetValue<DateTimeOffset>().Should().Be(w.At, $"document {id} was rewritten although its hash matched, or not written although it changed {where}");
			}

			// nothing is written once something has been moved or deleted: every document of the run arrived before that. The start of a delta
			// moves data too (the backfill of a side that changed schema), but that is before the first document is written.
			var requests = cluster.Requests.Skip(outcome.RequestsAtFirstWrite).Take(outcome.RequestsAfter - outcome.RequestsAtFirstWrite).ToArray();
			var firstMove = Array.FindIndex(requests, r => r.MovesData);
			if (firstMove >= 0)
				requests.Skip(firstMove).Where(r => r.IsBulk).Should().BeEmpty($"a bulk request followed a change of the cluster {where}");
		}
	}

	[Test]
	public async Task AnIncrementalSyncLeavesTheClusterAsTheReferenceSaysWhateverTheSequenceOfRuns() =>
		await Run.List[1, 4].SampleAsync(runs => CheckAsync(SyncKind.Incremental, runs), iter: 60);

	[Test]
	public async Task ADeltaSyncLeavesTheClusterAsTheReferenceSaysWhateverTheSequenceOfRuns() =>
		await Run.List[1, 4].SampleAsync(runs => CheckAsync(SyncKind.Delta, runs), iter: 60);

	[Test]
	public async Task AnOlderDeploymentChangesNothingWhateverItsSchema()
	{
		await Gen.Select(Gen.Int[0, 1], Gen.Bool, Gen.Bool).SampleAsync(async x =>
		{
			var (variant, incremental, sameVersion) = x;
			var kind = incremental ? SyncKind.Incremental : SyncKind.Delta;
			var cluster = new ModelCluster();
			var driver = new SyncDriver(cluster, kind);
			string[]? extra(int v) => v == 1 ? ["added"] : null;
			var docs = SyncDriver.Docs("a=x", "b=y");
			(await driver.RunAsync(docs, SyncDriver.Primary(extra(0), "2.0.0"), SyncDriver.Secondary(extra(0), "2.0.0"))).Completed.Should().BeTrue();
			var hashes = (cluster.TemplateHash("primary"), cluster.TemplateHash("secondary"));

			var older = sameVersion ? "2.0.0" : "1.0.0";
			var outcome = await driver.RunAsync(docs, SyncDriver.Primary(extra(variant), older), SyncDriver.Secondary(extra(variant), older));

			outcome.Completed.Should().BeTrue();
			if (!sameVersion)
				(cluster.TemplateHash("primary"), cluster.TemplateHash("secondary")).Should().Be(hashes, "an older deployment must not overwrite the templates of a newer one");
			driver.Content(PrimaryRead).Should().Equal(new SortedDictionary<string, string> { ["a"] = "x", ["b"] = "y" });
		}, iter: 30);
	}
}
