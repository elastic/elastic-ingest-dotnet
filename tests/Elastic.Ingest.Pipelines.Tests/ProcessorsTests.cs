// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Elastic.Ingest.Pipelines;
using TUnit.Core;

namespace Elastic.Ingest.Pipelines.Tests;

/// <summary>The processors on their own: no host, no channel, no clock. A processor is a function of a batch.</summary>
public class ProcessorsTests
{
	private static Item[] Batch(params int[] ids) => ids.Select(i => new Item(i)).ToArray();

	private static int[] Run<TIn>(BatchProcessor<TIn, Item> processor, TIn[] batch)
	{
		var output = new List<Item>();
		processor(batch, output);
		return output.Select(i => i.Id).ToArray();
	}

	[Test]
	public void IdentityKeepsEverythingInOrder() =>
		Run(Processors.Identity<Item>(), Batch(3, 1, 2)).Should().Equal(3, 1, 2);

	[Test]
	public void FilterKeepsWhatThePredicateAccepts() =>
		Run(Processors.Filter<Item>(i => i.Id > 1), Batch(3, 1, 2)).Should().Equal(3, 2);

	[Test]
	public void MapTurnsEveryEventIntoAnother() =>
		Run(Processors.Map<Item, Item>(i => new Item(i.Id * 2)), Batch(1, 2)).Should().Equal(2, 4);

	[Test]
	public void FlatMapTurnsAnEventIntoNoneOneOrSeveral() =>
		Run(Processors.FlatMap<Item, Item>(i => Enumerable.Range(0, i.Id).Select(n => new Item(i.Id * 10 + n))), Batch(0, 1, 2)).Should().Equal(10, 20, 21);

	[Test]
	public void ThenRunsTheSecondOnWhatTheFirstProduced() =>
		Run(Processors.Filter<Item>(i => i.Id > 1).Then(Processors.Map<Item, Item>(i => new Item(i.Id + 100))), Batch(1, 2, 3)).Should().Equal(102, 103);

	[Test]
	public void ThenWithNothingLeftAfterTheFirstProducesNothing()
	{
		var secondRan = false;
		var chain = Processors.Filter<Item>(_ => false).Then<Item, Item, Item>((input, output) => secondRan = true);
		Run(chain, Batch(1, 2)).Should().BeEmpty();
		secondRan.Should().BeFalse();
	}

	[Test]
	public void LinqFiltersAndMaps() =>
		Run(Processors.Linq<Item, Item>(b => b.Where(i => i.Id % 2 == 1).Select(i => new Item(i.Id + 1))), Batch(1, 2, 3)).Should().Equal(2, 4);

	[Test]
	public void LinqCanSplitAnEventWithSelectMany() =>
		Run(Processors.Linq<Item, Item>(b => b.SelectMany(i => new[] { new Item(i.Id * 10), new Item(i.Id * 10 + 1) })), Batch(1, 2)).Should().Equal(10, 11, 20, 21);

	[Test]
	public void LinqGroupingOnlySeesTheBatchItWasGiven()
	{
		var dedupe = Processors.Linq<Item, Item>(b => b.GroupBy(i => i.Id).Select(g => g.First()));
		var first = Run(dedupe, Batch(1, 1, 2));
		var second = Run(dedupe, Batch(1, 3));
		first.Should().Equal(1, 2);
		second.Should().Equal(1, 3); // 1 again: a second batch does not know the first
	}

	[Test]
	public void LinqHasFinishedWhenTheProcessorReturnsSoNothingLazyOutlivesTheBatch()
	{
		var enumerated = 0;
		var processor = Processors.Linq<Item, Item>(b => b.Select(i =>
		{
			enumerated++;
			return i;
		}));
		var output = new List<Item>();
		processor(Batch(1, 2, 3), output);
		enumerated.Should().Be(3);
		output.Should().HaveCount(3);
	}

	[Test]
	public void LinqChainsWithTheSpanBasedProcessors() =>
		Run(Processors.Filter<Item>(i => i.Id > 1).Then(Processors.Linq<Item, Item>(b => b.Select(i => new Item(i.Id * 2)))), Batch(1, 2, 3)).Should().Equal(4, 6);
}
