// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Tests.Cluster.SyncDriver;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>
/// A channel bootstraps itself before its first export. The workflows bootstrap their channels in <c>StartAsync</c>, so the channels must
/// take that for their bootstrap: between the first write and the end of the run no template is touched again.
/// </summary>
public class WorkflowBootstrapTests
{
	private static bool IsTemplateRequest(ModelRequest r) =>
		r.Path.StartsWith("_component_template", StringComparison.Ordinal) || r.Path.StartsWith("_index_template", StringComparison.Ordinal);

	[Test]
	[Arguments(SyncKind.Incremental)]
	[Arguments(SyncKind.Delta)]
	public async Task AWorkflowBootstrapsItsChannelsOnceInStartAndNotAgainWhenItWrites(SyncKind kind)
	{
		var c = new ModelCluster();
		var d = new SyncDriver(c, kind);

		// the first run makes everything, the second reuses it, the third changes the schema of the primary: every start path
		var runs = new[]
		{
			await d.RunAsync(Docs("a", "b", "c")),
			await d.RunAsync(Docs("b", "c", "d")),
			await d.RunAsync(Docs("c", "d", "e"), primary: Primary(extraFields: ["added"]))
		};

		runs.Should().OnlyContain(r => r.Completed);
		foreach (var run in runs)
		{
			var afterTheStart = c.Requests.Skip(run.RequestsAtFirstWrite).Take(run.RequestsAfter - run.RequestsAtFirstWrite);
			afterTheStart.Should().NotContain(r => IsTemplateRequest(r), "the templates were bootstrapped in StartAsync, a second bootstrap before the first export is a wasted round trip");
		}
	}

	[Test]
	public async Task AWorkflowThatWasToldNotToBootstrapLeavesTheTemplatesAlone()
	{
		var c = new ModelCluster();
		var d = new SyncDriver(c, SyncKind.Incremental);

		var run = await d.RunAsync(Docs("a", "b"), method: BootstrapMethod.None);

		c.Requests.Should().NotContain(r => IsTemplateRequest(r) && r.Method != "GET", "BootstrapMethod.None is for the channels the workflow makes as well");
		run.RequestsAtFirstWrite.Should().BeGreaterThan(0);
	}
}
