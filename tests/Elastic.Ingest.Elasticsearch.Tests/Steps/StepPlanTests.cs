// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Steps;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Steps;

public class StepPlanTests
{
	private static readonly ContextKey<string>[] Keys = [new("a"), new("b"), new("c"), new("d")];

	private sealed record Shape(int[] Requires, int[] Provides);

	private static readonly Gen<int[]> Subset = Gen.Int[0, Keys.Length - 1].List[0, 3].Select(l => l.Distinct().ToArray());

	private static readonly Gen<Shape> StepShape = Gen.Select(Subset, Subset).Select((r, p) => new Shape(r, p));

	// the reference: a plan is valid when every key a step requires was provided by an earlier step or is available from the start
	private static bool Valid(Shape[] steps, int[] available)
	{
		var provided = available.ToHashSet();
		foreach (var s in steps)
		{
			if (s.Requires.Any(r => !provided.Contains(r)))
				return false;
			foreach (var p in s.Provides)
				provided.Add(p);
		}
		return true;
	}

	[Test]
	public void APlanIsAcceptedExactlyWhenEveryRequiredKeyIsProvidedBeforeTheStepThatNeedsIt() =>
		Gen.Select(StepShape.List[0, 5], Subset).Sample((shapes, available) =>
		{
			var steps = shapes.Select((s, i) => (IIngestStep)new FakeStep($"s{i}", requires: s.Requires.Select(k => (ContextKey)Keys[k]), provides: s.Provides.Select(k => (ContextKey)Keys[k]))).ToArray();
			var create = () => StepPlan.Create(available.Select(k => (ContextKey)Keys[k]), steps);

			if (Valid(shapes.ToArray(), available))
				create().Steps.Should().Equal(steps);
			else
				create.Should().Throw<ArgumentException>();
		}, iter: 300);

	[Test]
	public void TheMessageNamesTheStepAndTheKeyThatIsMissing()
	{
		var create = () => StepPlan.Create(new FakeStep("first"), new FakeStep("second", requires: [Keys[2]]));

		create.Should().Throw<ArgumentException>().WithMessage("*'second'*'c'*");
	}

	[Test]
	public void AKeyProvidedByALaterStepDoesNotCount()
	{
		var create = () => StepPlan.Create(new FakeStep("needs", requires: [Keys[0]]), FakeStep.Providing("provides", Keys[0]));

		create.Should().Throw<ArgumentException>();
	}

	[Test]
	public void AStepNameIsUniqueWithinAPlan()
	{
		var create = () => StepPlan.Create(new FakeStep("same"), new FakeStep("same"));

		create.Should().Throw<ArgumentException>().WithMessage("*'same'*");
	}

	[Test]
	public void AKeyIsAnInstanceNotAName()
	{
		var other = new ContextKey<string>("a");
		var create = () => StepPlan.Create(FakeStep.Providing("provides", Keys[0]), new FakeStep("needs", requires: [other]));

		create.Should().Throw<ArgumentException>("a key of the same name is another slot");
	}
}
