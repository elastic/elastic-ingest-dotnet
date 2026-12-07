// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.Steps;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests;

/// <summary>The sync mode over its whole input space: three booleans, eight cases, each one written down.</summary>
public class SyncModeDecisionTests
{
	private static readonly bool[] Both = [false, true];

	private static IEnumerable<(bool SecondaryExists, bool PrimaryRolledOver, bool SecondaryRolledOver)> Inputs() =>
		from e in Both from p in Both from s in Both select (e, p, s);

	[Test]
	public void TheDecisionIsTheTruthTableOfTheOrchestrators()
	{
		var expected = new Dictionary<(bool, bool, bool), IngestSyncStrategy>
		{
			[(false, false, false)] = IngestSyncStrategy.Multiplex,
			[(false, false, true)] = IngestSyncStrategy.Multiplex,
			[(false, true, false)] = IngestSyncStrategy.Multiplex,
			[(false, true, true)] = IngestSyncStrategy.Multiplex,
			[(true, false, false)] = IngestSyncStrategy.Reindex,
			[(true, false, true)] = IngestSyncStrategy.Multiplex,
			[(true, true, false)] = IngestSyncStrategy.Reindex,
			[(true, true, true)] = IngestSyncStrategy.Multiplex,
		};
		Inputs().Count().Should().Be(8);
		foreach (var (e, p, s) in Inputs())
			SyncModeDecision.Decide(e, p, s).Should().Be(expected[(e, p, s)], $"exists={e}, primary rolled={p}, secondary rolled={s}");
	}

	[Test]
	public void ReindexNeedsALiveSecondary()
	{
		foreach (var (e, p, s) in Inputs().Where(i => !i.SecondaryExists))
			SyncModeDecision.Decide(e, p, s).Should().Be(IngestSyncStrategy.Multiplex);
	}

	[Test]
	public void ARolledSecondaryIsMultiplexed()
	{
		foreach (var (e, p, s) in Inputs().Where(i => i.SecondaryRolledOver))
			SyncModeDecision.Decide(e, p, s).Should().Be(IngestSyncStrategy.Multiplex, "a rebuilt secondary is fresh, so the branch that reindexes a rolled secondary can never be reached");
	}

	[Test]
	public void ThePrimaryNeverDecides()
	{
		foreach (var (e, _, s) in Inputs())
			SyncModeDecision.Decide(e, false, s).Should().Be(SyncModeDecision.Decide(e, true, s));
	}
}
