// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.Helpers;
using Elastic.Transport;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>The polls of a server task wait on the clock they are given: with a fake one, nothing moves until the test says so.</summary>
public class TaskMonitorClockTests
{
	private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

	private static async Task<ModelCluster> ClusterWithAnIndexAsync(int polls)
	{
		var c = new ModelCluster { TaskPollsBeforeCompletion = polls };
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.PUT, "docs-1", PostData.String("{}"));
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.POST, "docs-1/_bulk", PostData.String("{\"index\":{\"_id\":\"1\"}}\n{\"batch_index_date\":\"2026-01-01T00:00:00+00:00\"}\n"));
		return c;
	}

	// Advances the clock one poll interval at a time and counts how many it took for the task to be done. The count has a floor but no
	// ceiling: an advance that lands before the poll in flight reached its wait is spent on nothing, and how often that happens depends on the load.
	private static async Task<int> AdvanceUntilDoneAsync(Task task, FakeTimeProvider time)
	{
		await Task.Delay(100);
		task.IsCompleted.Should().BeFalse("nothing moves while the clock stands still");
		var advances = 0;
		while (!task.IsCompleted && advances < 20)
		{
			await Task.Delay(20); // let the poll in flight reach its wait
			if (task.IsCompleted)
				break;
			time.Advance(Interval);
			advances++;
		}
		task.IsCompleted.Should().BeTrue("the task completes once the clock has moved past enough polls");
		await task;
		return advances;
	}

	[Test]
	public async Task AReindexWaitsOnTheClockItIsGiven()
	{
		var c = await ClusterWithAnIndexAsync(polls: 2);
		var time = new FakeTimeProvider();
		var reindex = new ServerReindex(c.Transport, new ServerReindexOptions { Source = "docs-1", Destination = "docs-2", PollInterval = Interval, TimeProvider = time });

		var run = reindex.RunAsync();
		var advances = await AdvanceUntilDoneAsync(run, time);

		advances.Should().BeGreaterThanOrEqualTo(2, "two polls answered that the task was still running, and each wait is one interval of the fake clock");
		(await run).IsCompleted.Should().BeTrue();
	}

	[Test]
	public async Task ADeleteByQueryWaitsOnTheClockItIsGiven()
	{
		var c = await ClusterWithAnIndexAsync(polls: 2);
		var time = new FakeTimeProvider();
		var dbq = new DeleteByQuery(c.Transport, new DeleteByQueryOptions
		{
			Index = "docs-1", QueryBody = """{"match_all":{}}""", PollInterval = Interval, TimeProvider = time
		});

		var run = dbq.RunAsync();
		var advances = await AdvanceUntilDoneAsync(run, time);

		advances.Should().BeGreaterThanOrEqualTo(2);
		(await run).IsCompleted.Should().BeTrue();
	}
}
