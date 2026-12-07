// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Enrichment;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests;

/// <summary>The split-and-retry rule of the enrichment over its input space, and the properties that make it safe.</summary>
public class ChunkRuleTests
{
	[Test]
	public void ADecisionIsTakenForEveryCombinationOfASmallDomain()
	{
		var seen = new HashSet<ChunkVerdict>();
		foreach (var error in new[] { false, true })
			foreach (var retryable in new[] { false, true })
				foreach (var stopping in new[] { false, true })
					for (var depth = 0; depth <= 3; depth++)
						for (var size = 1; size <= 9; size++)
						{
							var v = ChunkRule.Decide(error, retryable, depth, 2, size, 2, stopping);
							seen.Add(v);
							if (!error)
								v.Should().Be(ChunkVerdict.Accept, "a chunk that completed is accepted");
							else if (!retryable || depth >= 2 || stopping)
								v.Should().Be(ChunkVerdict.Fail, "retrying needs a retryable failure, a retry left and a run that is not stopping");
							else if (size <= 2)
								v.Should().Be(ChunkVerdict.GiveUpAtMinimum, "a chunk at the minimum cannot be cut");
							else
								v.Should().Be(ChunkVerdict.Split);
						}
		seen.Should().BeEquivalentTo([ChunkVerdict.Accept, ChunkVerdict.Fail, ChunkVerdict.GiveUpAtMinimum, ChunkVerdict.Split]);
	}

	[Test]
	public void ChunkingKeepsEveryDocumentOnceAndInOrder() =>
		Gen.Int[0, 300].SelectMany(n => Gen.Int[1, 40].Select(size => (n, size)))
			.Sample(t =>
			{
				var source = Enumerable.Range(0, t.n).ToList();
				var chunks = ChunkRule.Chunk(source, t.size);
				return chunks.SelectMany(c => c).SequenceEqual(source)
					&& chunks.All(c => c.Count >= 1 && c.Count <= t.size)
					&& chunks.Take(chunks.Count - 1).All(c => c.Count == t.size);
			}, iter: 200);

	[Test]
	public void ASplitAlwaysMakesPiecesStrictlySmaller() =>
		Gen.Int[2, 500].SelectMany(size => Gen.Int[1, size].Select(min => (size, min)))
			.Sample(t => ChunkRule.Decide(true, true, 0, 5, t.size, t.min, false) != ChunkVerdict.Split || ChunkRule.RetrySize(t.size, t.min) < t.size, iter: 200);

	[Test]
	public void RetriesTerminateAndLoseNoDocumentWhateverTheChunkSizeAndTheFailures() =>
		Gen.Int[1, 400].SelectMany(n => Gen.Int[1, 8].SelectMany(min => Gen.Int[0, 5].Select(max => (n, min, max))))
			.Sample(t =>
			{
				// every chunk fails: the tree of splits has to end, and its leaves hold every document exactly once
				var docs = Enumerable.Range(0, t.n).ToList();
				var queue = new Queue<(List<int> Docs, int Depth)>(ChunkRule.Chunk(docs, 20).Select(c => (c, 0)));
				var leaves = new List<int>();
				var steps = 0;
				while (queue.Count > 0)
				{
					steps++;
					if (steps > 100_000)
						return false;
					var (chunk, depth) = queue.Dequeue();
					if (ChunkRule.Decide(true, true, depth, t.max, chunk.Count, t.min, false) == ChunkVerdict.Split)
						foreach (var sub in ChunkRule.Chunk(chunk, ChunkRule.RetrySize(chunk.Count, t.min)))
							queue.Enqueue((sub, depth + 1));
					else
						leaves.AddRange(chunk);
				}
				return leaves.OrderBy(x => x).SequenceEqual(docs);
			}, iter: 100);
}
