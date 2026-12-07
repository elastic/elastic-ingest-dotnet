// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.Steps;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Steps;

public class StepPlanRunnerTests
{
	private static readonly ContextKey<string> Key = new("key");

	private static IngestContext Context(BootstrapMethod method = BootstrapMethod.Failure) => new(TestSetup.SharedTransport, method);

	private static FakeStep Fails(string name, Exception? error = null) =>
		new(name, (_, _) => Task.FromResult(StepOutcome.Failed($"{name} failed", error)));

	[Test]
	public async Task StepsRunInOrderAndShareWhatTheyProvide()
	{
		string? seen = null;
		var reader = new FakeStep("reader", (c, _) =>
		{
			seen = c.Get(Key);
			return Task.FromResult(StepOutcome.Succeeded());
		}, requires: [Key]);
		var plan = StepPlan.Create(FakeStep.Providing("writer", Key), reader);

		var result = await StepPlanRunner.RunAsync(plan, Context());

		result.Completed.Should().BeTrue();
		result.Steps.Select(s => s.Step).Should().Equal("writer", "reader");
		seen.Should().Be("writer");
	}

	[Test]
	public async Task AnEmptyPlanCompletes()
	{
		var result = await StepPlanRunner.RunAsync(StepPlan.Create(), Context());

		result.Completed.Should().BeTrue();
		result.Steps.Should().BeEmpty();
	}

	[Test]
	[Arguments(BootstrapMethod.Failure)]
	[Arguments(BootstrapMethod.Silent)]
	public async Task NoStepRunsAfterTheFirstFailure(BootstrapMethod method)
	{
		var after = new FakeStep("after");
		var plan = StepPlan.Create(new FakeStep("before"), Fails("middle"), after);

		try { await StepPlanRunner.RunAsync(plan, Context(method)); } catch (InvalidOperationException) { }

		after.Runs.Should().Be(0);
	}

	[Test]
	public async Task TheFailureOfAStepIsThrownOnceWithFailure()
	{
		var error = new InvalidOperationException("the cluster said no");
		var plan = StepPlan.Create(Fails("step", error));

		var run = async () => await StepPlanRunner.RunAsync(plan, Context());

		(await run.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(error);
	}

	[Test]
	public async Task AFailureWithoutAnExceptionIsThrownWithItsMessage()
	{
		var run = async () => await StepPlanRunner.RunAsync(StepPlan.Create(Fails("step")), Context());

		await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("step failed");
	}

	[Test]
	public async Task SilentNeverThrowsAndSaysWhatFailed()
	{
		var plan = StepPlan.Create(Fails("a", new InvalidOperationException("boom")), new FakeStep("b"));

		var result = await StepPlanRunner.RunAsync(plan, Context(BootstrapMethod.Silent));

		result.Completed.Should().BeFalse();
		result.Failure!.Value.Step.Should().Be("a");
		result.Failure.Value.Outcome.Error!.Message.Should().Be("boom");
	}

	[Test]
	public async Task SilentTurnsAnExceptionOfAStepIntoAFailure()
	{
		var plan = StepPlan.Create(new FakeStep("throws", (_, _) => throw new InvalidOperationException("boom")));

		var result = await StepPlanRunner.RunAsync(plan, Context(BootstrapMethod.Silent));

		result.Completed.Should().BeFalse();
		result.Failure!.Value.Outcome.Message.Should().Contain("throws").And.Contain("boom");
	}

	[Test]
	public async Task AnExceptionOfAStepIsThrownWithFailure()
	{
		var plan = StepPlan.Create(new FakeStep("throws", (_, _) => throw new InvalidOperationException("boom")));

		var run = async () => await StepPlanRunner.RunAsync(plan, Context());

		await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
	}

	[Test]
	public async Task ASkippedStepIsNotAFailureAndProvidesNothing()
	{
		var skipped = new FakeStep("skipped", (_, _) => Task.FromResult(StepOutcome.Skipped("up to date")), provides: [Key]);
		var after = new FakeStep("after");

		var result = await StepPlanRunner.RunAsync(StepPlan.Create(skipped, after), Context());

		result.Completed.Should().BeTrue();
		result.Steps[0].Outcome.Result.Should().Be(StepResult.Skipped);
		after.Runs.Should().Be(1);
	}

	[Test]
	public async Task AStepThatSkipsButProvidesHasFailed()
	{
		var lying = new FakeStep("lying", (c, _) =>
		{
			c.Set(Key, "x");
			return Task.FromResult(StepOutcome.Skipped());
		}, provides: [Key]);

		var result = await StepPlanRunner.RunAsync(StepPlan.Create(lying), Context(BootstrapMethod.Silent));

		result.Completed.Should().BeFalse();
		result.Failure!.Value.Outcome.Message.Should().Contain("skipped but provided 'key'");
	}

	[Test]
	public async Task AStepThatSucceedsWithoutProvidingWhatItDeclaredHasFailed()
	{
		var forgetful = new FakeStep("forgetful", provides: [Key]);

		var result = await StepPlanRunner.RunAsync(StepPlan.Create(forgetful), Context(BootstrapMethod.Silent));

		result.Completed.Should().BeFalse();
		result.Failure!.Value.Outcome.Message.Should().Contain("without providing 'key'");
	}

	[Test]
	public async Task AStepThatNeedsAKeyOnlyASkippedStepProvidesHasFailed()
	{
		var skipped = new FakeStep("skipped", (_, _) => Task.FromResult(StepOutcome.Skipped()), provides: [Key]);
		var needs = new FakeStep("needs", requires: [Key]);

		var result = await StepPlanRunner.RunAsync(StepPlan.Create(skipped, needs), Context(BootstrapMethod.Silent));

		result.Completed.Should().BeFalse();
		needs.Runs.Should().Be(0, "the step that needs the key did not run");
		result.Failure!.Value.Outcome.Message.Should().Contain("requires 'key'");
	}

	[Test]
	public async Task CancellationStopsTheRunWhateverTheMethod()
	{
		using var cts = new CancellationTokenSource();
		var after = new FakeStep("after");
		var cancelling = new FakeStep("cancelling", (_, _) =>
		{
			cts.Cancel();
			return Task.FromResult(StepOutcome.Succeeded());
		});

		var run = async () => await StepPlanRunner.RunAsync(StepPlan.Create(cancelling, after), Context(BootstrapMethod.Silent), cts.Token);

		await run.Should().ThrowAsync<OperationCanceledException>();
		after.Runs.Should().Be(0);
	}

	[Test]
	public async Task AContextKeyIsSetOnce()
	{
		var context = Context();
		context.Set(Key, "one");

		var again = () => context.Set(Key, "two");

		again.Should().Throw<InvalidOperationException>();
		context.Get(Key).Should().Be("one");
		await Task.CompletedTask;
	}
}
