// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.Enrichment;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Transport;
using Elastic.Transport.VirtualizedCluster;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Tests.Cluster.SyncDriver;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>The steps a caller adds to a sync workflow: when they run, what they can read, and what happens when one fails.</summary>
public class IngestStepsTests
{
	private sealed class Step(
		string name,
		Func<IngestContext, Task<StepOutcome>> run,
		bool mutates = false,
		IReadOnlyCollection<ContextKey>? requires = null
	) : IIngestStep
	{
		public string Name => name;
		public IReadOnlyCollection<ContextKey> Requires { get; } = requires ?? [];
		public IReadOnlyCollection<ContextKey> Provides { get; } = [];
		public bool MutatesCluster => mutates;
		public Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default) => run(context);
	}

	private static void Json(IIncrementalSyncOptions<ModelDocument> o)
	{
		o.ConfigurePrimary = c => c.SerializerContext = ModelContext.Default;
		o.ConfigureSecondary = c => c.SerializerContext = ModelContext.Default;
	}

	[Test]
	public async Task APreBootstrapStepRunsBeforeAnythingIsBootstrapped()
	{
		var c = new ModelCluster();
		var seen = -1;
		using var run = IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary(), o =>
		{
			Json(o);
			o.PreBootstrapSteps.Add(new Step("before", _ =>
			{
				seen = c.Requests.Count(r => r.Method == "PUT" && r.Path.Contains("_index_template"));
				return Task.FromResult(StepOutcome.Succeeded());
			}));
		});
		_ = await run.StartAsync(BootstrapMethod.Failure);

		seen.Should().Be(0, "no template had been written when the step ran");
		c.Requests.Should().Contain(r => r.Method == "PUT" && r.Path.Contains("_index_template"));
	}

	[Test]
	public async Task PrepareAndCompleteStepsSeeWhatTheWorkflowResolvedAndRunAtTheirPlace()
	{
		var c = new ModelCluster();
		var order = new List<string>();
		string? primaryWrite = null, secondaryRead = null;
		string[] primaryReadIndices = [];
		IngestSyncStrategy? strategy = null;
		using var run = IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary(), o =>
		{
			Json(o);
			o.PrepareSteps.Add(new Step("prepare", ctx =>
			{
				order.Add("prepare");
				primaryWrite = ctx.Get(WorkflowKeys.PrimaryWriteAlias);
				strategy = ctx.Get(WorkflowKeys.Strategy);
				return Task.FromResult(StepOutcome.Succeeded());
			}, requires: [WorkflowKeys.PrimaryWriteAlias, WorkflowKeys.Strategy]));
			o.CompleteSteps.Add(new Step("complete-1", ctx =>
			{
				order.Add("complete-1");
				secondaryRead = ctx.Get(WorkflowKeys.SecondaryReadAlias);
				// the built-in completion has swapped the aliases by now
				primaryReadIndices = c.IndicesOf(PrimaryRead);
				return Task.FromResult(StepOutcome.Succeeded());
			}));
			o.CompleteSteps.Add(new Step("complete-2", _ =>
			{
				order.Add("complete-2");
				return Task.FromResult(StepOutcome.Succeeded());
			}));
		});

		_ = await run.StartAsync(BootstrapMethod.Failure);
		order.Should().Equal("prepare");
		run.TryWrite(new ModelDocument { Id = "a", Content = "a" }).Should().BeTrue();
		(await run.CompleteAsync()).Should().BeTrue();

		order.Should().Equal("prepare", "complete-1", "complete-2");
		primaryWrite.Should().StartWith(PrimaryTarget);
		secondaryRead.Should().Be(SecondaryRead);
		strategy.Should().Be(IngestSyncStrategy.Multiplex);
		primaryReadIndices.Should().HaveCount(1);
	}

	[Test]
	public async Task ACompleteStepThatFailedIsRetriedWithoutRepeatingTheStepsThatFinished()
	{
		var c = new ModelCluster();
		var attempts = 0;
		using var run = IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary(), o =>
		{
			Json(o);
			o.CompleteSteps.Add(new Step("flaky", _ => Task.FromResult(++attempts == 1 ? StepOutcome.Failed("first attempt") : StepOutcome.Succeeded()), mutates: true));
		});
		_ = await run.StartAsync(BootstrapMethod.Failure);
		run.TryWrite(new ModelDocument { Id = "a", Content = "a" }).Should().BeTrue();

		var first = async () => await run.CompleteAsync();
		await first.Should().ThrowAsync<Exception>();
		var swaps = c.Requests.Count(r => r.Path.EndsWith("_aliases", StringComparison.Ordinal));
		var write = () => run.TryWrite(new ModelDocument { Id = "b", Content = "b" });
		write.Should().Throw<InvalidOperationException>("a completion that changed the cluster refuses writes until it is resumed");

		(await run.CompleteAsync()).Should().BeTrue();
		attempts.Should().Be(2);
		c.Requests.Count(r => r.Path.EndsWith("_aliases", StringComparison.Ordinal)).Should().Be(swaps, "the alias swaps of the first attempt are not repeated");
	}

	[Test]
	public async Task BackfillRolledOverAsAPrepareStepFillsTheNewIndexBeforeTheFirstWrite()
	{
		var c = new ModelCluster();
		var d = new SyncDriver(c, SyncKind.Delta);
		_ = await d.RunAsync(Docs("a", "b"));
		var oldPrimary = c.IndicesOf(PrimaryRead).Single();
		var progress = new List<RolloverBackfillProgress>();

		using var run = IngestWorkflows.DeltaSync<ModelDocument>(c.Transport, Primary(["added"]), Secondary(), o =>
		{
			o.BatchTimestamp = d.NextBatch;
			o.ConfigurePrimary = x => x.SerializerContext = ModelContext.Default;
			o.ConfigureSecondary = x => x.SerializerContext = ModelContext.Default;
			o.PrepareSteps.Add(IngestSteps.BackfillRolledOver(progress.Add));
		});
		var context = await run.StartAsync(BootstrapMethod.Failure);

		context.PrimaryRollover!.RolledOver.Should().BeTrue();
		progress.Should().NotBeEmpty("the step reports each poll of the backfill");
		progress.Last().Completed.Should().BeTrue();
		run.TryWrite(new ModelDocument { Id = "c", Content = "c" }).Should().BeTrue("nothing is left to backfill, so documents are accepted");
		(await run.CompleteAsync()).Should().BeTrue();

		var primary = c.IndicesOf(PrimaryRead).Single();
		primary.Should().NotBe(oldPrimary);
		d.Content(PrimaryRead).Keys.Should().Equal("a", "b", "c");
	}

	[Test]
	public void AStepThatNeedsWhatNothingProvidesIsRefusedWhenTheWorkflowIsBuilt()
	{
		var c = new ModelCluster();

		var rollover = () => IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary(), o => o.PrepareSteps.Add(IngestSteps.BackfillRolledOver()));
		rollover.Should().Throw<ArgumentException>("only the delta workflow has rollover backfills");

		var twice = () => IngestWorkflows.DeltaSync<ModelDocument>(c.Transport, Primary(), Secondary(), o =>
		{
			o.CompleteSteps.Add(new Step("same", _ => Task.FromResult(StepOutcome.Succeeded())));
			o.CompleteSteps.Add(new Step("same", _ => Task.FromResult(StepOutcome.Succeeded())));
		});
		twice.Should().Throw<ArgumentException>("the names of the steps of a plan are unique");

		var early = () => IngestWorkflows.DeltaSync<ModelDocument>(c.Transport, Primary(), Secondary(), o =>
			o.PreBootstrapSteps.Add(new Step("early", _ => Task.FromResult(StepOutcome.Succeeded()), requires: [WorkflowKeys.PrimaryWriteAlias])));
		early.Should().Throw<ArgumentException>("nothing is resolved before the bootstrap");
	}

	private static ITransport EnrichmentTransport() =>
		Virtual.Elasticsearch
			.Bootstrap(1)
			.ClientCalls(r => r.SucceedAlways().ReturnResponse(new { hits = new { hits = Array.Empty<object>() } }))
			.StaticNodePool()
			.Settings(s => s.DisablePing().EnableDebugMode())
			.RequestHandler;

	[Test]
	public async Task TheAiEnrichStepEnrichesTheSecondaryThroughItsReadAliasAndReportsProgress()
	{
		var transport = EnrichmentTransport();
		using var enrichment = new AiEnrichmentOrchestrator(transport, new FakeAiEnrichmentProvider());
		var seen = new List<AiEnrichmentProgress>();
		var context = new IngestContext(transport);
		context.Set(WorkflowKeys.SecondaryReadAlias, "secondary-search");

		var outcome = await IngestSteps.AiEnrich(enrichment, onProgress: seen.Add).RunAsync(context);

		outcome.Result.Should().Be(StepResult.Succeeded);
		seen.Should().NotBeEmpty();
		seen.Last().Phase.Should().Be(AiEnrichmentPhase.Complete);
	}

	[Test]
	public async Task TheAiEnrichmentInitializeStepInitializesTheEnrichment()
	{
		var transport = EnrichmentTransport();
		using var enrichment = new AiEnrichmentOrchestrator(transport, new FakeAiEnrichmentProvider());

		var outcome = await IngestSteps.AiEnrichmentInitialize(enrichment).RunAsync(new IngestContext(transport));

		outcome.Result.Should().Be(StepResult.Succeeded);
	}

	[Test]
	public void TheAiStepsFindTheirPlaceInAWorkflow()
	{
		var c = new ModelCluster();
		using var enrichment = new AiEnrichmentOrchestrator(c.Transport, new FakeAiEnrichmentProvider());

		using var ok = IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary(), o =>
		{
			o.PreBootstrapSteps.Add(IngestSteps.AiEnrichmentInitialize(enrichment));
			o.CompleteSteps.Add(IngestSteps.AiEnrich(enrichment));
		});

		var early = () => IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary(), o => o.PreBootstrapSteps.Add(IngestSteps.AiEnrich(enrichment)));
		early.Should().Throw<ArgumentException>("the secondary read alias is not known before the bootstrap");
		var none = () => IngestSteps.AiEnrich(null!);
		none.Should().Throw<ArgumentNullException>();
	}
}
