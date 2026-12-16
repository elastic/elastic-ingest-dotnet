// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;

namespace Elastic.Ingest.Pipelines;

/// <summary>
/// The processors a pipeline is usually made of. Every shape of pipeline is one of them: <c>in, out</c> is <see cref="Identity{T}"/>, <c>in, filter, out</c> is
/// <see cref="Filter{T}"/>, <c>in, map, out</c> is <see cref="Map{TIn,TOut}"/>, and a longer chain is <see cref="Then{TIn,TMid,TOut}"/>.
/// </summary>
public static class Processors
{
	/// <summary>Passes every event on as it is.</summary>
	public static BatchProcessor<T, T> Identity<T>() =>
		static (input, output) =>
		{
			for (var i = 0; i < input.Length; i++)
				output.Add(input[i]);
		};

	/// <summary>Keeps the events the predicate accepts.</summary>
	public static BatchProcessor<T, T> Filter<T>(Func<T, bool> keep) =>
		(input, output) =>
		{
			for (var i = 0; i < input.Length; i++)
				if (keep(input[i]))
					output.Add(input[i]);
		};

	/// <summary>Turns every event into another.</summary>
	public static BatchProcessor<TIn, TOut> Map<TIn, TOut>(Func<TIn, TOut> map) =>
		(input, output) =>
		{
			for (var i = 0; i < input.Length; i++)
				output.Add(map(input[i]));
		};

	/// <summary>Turns every event into none, one or several.</summary>
	public static BatchProcessor<TIn, TOut> FlatMap<TIn, TOut>(Func<TIn, IEnumerable<TOut>> map) =>
		(input, output) =>
		{
			for (var i = 0; i < input.Length; i++)
				output.AddRange(map(input[i]));
		};

	/// <summary>
	/// A processor written as a LINQ query over the batch: <c>batch =&gt; batch.Where(e =&gt; e.Level != "debug").Select(Enrich)</c>.
	/// The query runs to completion inside the export, before the batch's buffer is returned, so deferred execution never outlives the batch.
	/// It costs one array copy of the batch and the query's iterators per batch (not per event); the span based processors cost neither.
	/// </summary>
	public static BatchProcessor<TIn, TOut> Linq<TIn, TOut>(Func<IEnumerable<TIn>, IEnumerable<TOut>> query) =>
		(input, output) => output.AddRange(query(input.ToArray()));

	/// <summary>Runs <paramref name="second"/> on what <paramref name="first"/> produced, as one processor: a chain costs no hop.</summary>
	public static BatchProcessor<TIn, TOut> Then<TIn, TMid, TOut>(this BatchProcessor<TIn, TMid> first, BatchProcessor<TMid, TOut> second) =>
		(input, output) =>
		{
			var middle = new List<TMid>(input.Length);
			first(input, middle);
			if (middle.Count == 0)
				return;
#if NET8_0_OR_GREATER
		// the span is of the items of the list itself, valid while nothing is added to it
		second(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(middle), output);
#else
			second(middle.ToArray(), output);
#endif
		};
}
