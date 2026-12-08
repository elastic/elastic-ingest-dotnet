// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Mapping;
using AwesomeAssertions;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests;

public class StrategyFactoryTests
{
	private static ElasticsearchTypeContext CreateIndexContext(string writeTarget = "my-docs") =>
		new(
			() => "{}", () => "{}", () => "{}",
			"hash", "sh", "mh",
			new IndexStrategy { WriteTarget = writeTarget },
			new SearchStrategy(),
			EntityTarget.Index)
		{
			MappedType = typeof(TestDocument),
		};

	private static ElasticsearchTypeContext CreateDataStreamContext() =>
		new(
			() => "{}", () => "{}", () => "{}",
			"hash", "sh", "mh",
			new IndexStrategy { Type = "logs", Dataset = "myapp", Namespace = "default", DataStreamName = "logs-myapp-default" },
			new SearchStrategy(),
			EntityTarget.DataStream)
		{
			MappedType = typeof(TestDocument),
		};

	private static ElasticsearchTypeContext CreateWiredStreamContext(
		WiredStreamIngestEndpoint endpoint = WiredStreamIngestEndpoint.Logs) =>
		new(
			() => "{}", () => "{}", () => "{}",
			"hash", "sh", "mh",
			new IndexStrategy { Type = "logs", Dataset = "myapp", Namespace = "default" },
			new SearchStrategy(),
			EntityTarget.WiredStream)
		{
			WiredStreamIngestEndpoint = endpoint,
			MappedType = typeof(TestDocument),
		};

	private static ElasticsearchTypeContext CreateIndexContextWithAlias(
		string writeTarget, string readAlias, string datePattern = "yyyy.MM.dd") =>
		new(
			() => "{}", () => "{}", () => "{}",
			"hash", "sh", "mh",
			new IndexStrategy { WriteTarget = writeTarget, DatePattern = datePattern },
			new SearchStrategy { ReadAlias = readAlias },
			EntityTarget.Index)
		{
			MappedType = typeof(TestDocument),
		};

	private static ElasticsearchTypeContext CreateIndexContextWithContentHash(string writeTarget) =>
		new(
			() => "{}", () => "{}", () => "{}",
			"hash", "sh", "mh",
			new IndexStrategy { WriteTarget = writeTarget },
			new SearchStrategy(),
			EntityTarget.Index)
		{
			GetContentHash = static _ => "some-hash",
			MappedType = typeof(TestDocument),
		};

	private static ElasticsearchTypeContext CreateIndexContextWithMappingVersion(string version) =>
		new(
			() => "{}", () => "{}", () => "{}",
			"hash", "sh", "mh",
			new IndexStrategy { WriteTarget = "versioned-docs" },
			new SearchStrategy(),
			EntityTarget.Index)
		{
			MappedType = typeof(TestDocument),
			MappingVersion = version,
		};

	private static ElasticsearchTypeContext CreateDataStreamContextWithMappingVersion(string version) =>
		new(
			() => "{}", () => "{}", () => "{}",
			"hash", "sh", "mh",
			new IndexStrategy { Type = "logs", Dataset = "myapp", Namespace = "default", DataStreamName = "logs-myapp-default" },
			new SearchStrategy(),
			EntityTarget.DataStream)
		{
			MappedType = typeof(TestDocument),
			MappingVersion = version,
		};

	// --- IngestStrategy.Context ---

	[Test]
	public void ForContextSelectsIndexForIndexTarget()
	{
		var tc = CreateIndexContext();
		var strategy = IngestStrategy.Context<TestDocument>(tc);

		strategy.Target.BulkUrl.Should().Contain("_bulk");
		strategy.Bootstrap.Steps.Select(x => x.GetType()).Should().Equal(typeof(ComponentTemplateStep), typeof(IndexTemplateStep), typeof(IndexMappingPatchStep));
		strategy.AliasStrategy.Should().BeOfType<NoAliasStrategy>();
	}

	[Test]
	public void ForContextSelectsDataStreamForDataStreamTarget()
	{
		var tc = CreateDataStreamContext();
		var strategy = IngestStrategy.Context<TestDocument>(tc);

		strategy.Target.RefreshTargets.Should().Be(tc.ResolveDataStreamName());
		strategy.Target.BulkUrl.Should().StartWith($"{tc.ResolveDataStreamName()}/_bulk");
		strategy.AliasStrategy.Should().BeOfType<NoAliasStrategy>();
	}

	[Test]
	public void ForContextSelectsWiredStreamForWiredStreamTarget()
	{
		var tc = CreateWiredStreamContext();
		var strategy = IngestStrategy.Context<TestDocument>(tc);

		strategy.Target.BulkUrl.Should().StartWith("logs/_bulk");
		strategy.AliasStrategy.Should().BeOfType<NoAliasStrategy>();
	}

	// --- IngestStrategy.Index ---

	[Test]
	public void IndexStrategyResolvesTemplateNameFromWriteTarget()
	{
		var tc = CreateIndexContext("products");
		var strategy = IngestStrategy.Index<TestDocument>(tc);

		strategy.TemplateName.Should().Be("products-template");
		strategy.TemplateWildcard.Should().Be("products*",
			"fixed-name index (no DatePattern) uses trailing wildcard that matches the exact name");
	}

	[Test]
	public void IndexStrategyResolvesAliasWhenReadAliasIsSet()
	{
		var tc = CreateIndexContextWithAlias("catalog", "catalog-search");
		var strategy = IngestStrategy.Index<TestDocument>(tc);

		strategy.AliasStrategy.Should().BeOfType<LatestAndSearchAliasStrategy>();
	}

	[Test]
	public void IndexStrategyUsesNoAliasWhenReadAliasIsNull()
	{
		var tc = CreateIndexContext();
		var strategy = IngestStrategy.Index<TestDocument>(tc);

		strategy.AliasStrategy.Should().BeOfType<NoAliasStrategy>();
	}

	[Test]
	public void IndexStrategyAcceptsCustomBootstrap()
	{
		var tc = CreateIndexContext();
		var customBootstrap = BootstrapPlans.IndexWithIlm("my-policy");
		var strategy = IngestStrategy.Index<TestDocument>(tc, customBootstrap);

		strategy.Bootstrap.Should().BeSameAs(customBootstrap);
	}

	// --- IngestStrategy.DataStream ---

	[Test]
	public void DataStreamStrategyResolvesTemplateName()
	{
		var tc = CreateDataStreamContext();
		var strategy = IngestStrategy.DataStream<TestDocument>(tc);

		strategy.TemplateName.Should().Be("logs-myapp");
		strategy.TemplateWildcard.Should().Be("logs-myapp-*");
	}

	[Test]
	public void DataStreamStrategyWithRetentionBootstrapsTheDataStreamTemplate()
	{
		var tc = CreateDataStreamContext();
		var strategy = IngestStrategy.DataStream<TestDocument>(tc, "30d");

		strategy.Bootstrap.Steps.Select(x => x.GetType()).Should().Equal(typeof(ComponentTemplateStep), typeof(DataStreamTemplateStep));
	}

	[Test]
	public void DataStreamStrategyThrowsWithoutDataStreamName()
	{
		var tc = CreateIndexContext(); // Index context, no DataStreamName
		var act = () => IngestStrategy.DataStream<TestDocument>(tc);

		act.Should().Throw<InvalidOperationException>()
			.WithMessage("*DataStreamName*");
	}

	// --- IngestStrategy.WiredStream ---

	[Test]
	public void WiredStreamBootstrapsNothing()
	{
		var tc = CreateWiredStreamContext();
		var strategy = IngestStrategy.WiredStream<TestDocument>(tc);

		strategy.Bootstrap.Steps.Should().BeEmpty();
	}

	[Test]
	[Arguments(WiredStreamIngestEndpoint.Logs, "logs")]
	[Arguments(WiredStreamIngestEndpoint.LogsEcs, "logs.ecs")]
	[Arguments(WiredStreamIngestEndpoint.LogsOtel, "logs.otel")]
	public void WiredStreamUsesEndpointBulkPathPrefix(WiredStreamIngestEndpoint endpoint, string prefix)
	{
		var tc = CreateWiredStreamContext(endpoint);
		var strategy = IngestStrategy.WiredStream<TestDocument>(tc);

		strategy.Target.RefreshTargets.Should().Be(prefix);
		strategy.Target.BulkUrl.Should().StartWith($"{prefix}/_bulk");
	}

	[Test]
	public void WiredStreamContextResolvesBulkPathPrefix()
	{
		CreateWiredStreamContext(WiredStreamIngestEndpoint.LogsEcs)
			.ResolveWiredStreamBulkPathPrefix().Should().Be("logs.ecs");
		CreateWiredStreamContext(WiredStreamIngestEndpoint.LogsOtel)
			.ResolveWiredStreamBulkPathPrefix().Should().Be("logs.otel");
		CreateWiredStreamContext()
			.ResolveWiredStreamBulkPathPrefix().Should().Be("logs");
	}

	// --- BootstrapPlans ---

	[Test]
	public void DataStreamPlanHasCorrectSteps() =>
		BootstrapPlans.DataStream().Steps.Select(x => x.GetType()).Should().Equal(typeof(ComponentTemplateStep), typeof(DataStreamTemplateStep));

	[Test]
	public void DataStreamPlanWithRetentionHasCorrectSteps() =>
		BootstrapPlans.DataStream("90d").Steps.Select(x => x.GetType()).Should().Equal(typeof(ComponentTemplateStep), typeof(DataStreamTemplateStep));

	[Test]
	public void DataStreamWithIlmHasIlmAndComponentAndTemplateSteps() =>
		BootstrapPlans.DataStreamWithIlm("my-policy").Steps.Select(x => x.GetType()).Should()
			.Equal(typeof(IlmPolicyStep), typeof(ComponentTemplateStep), typeof(DataStreamTemplateStep));

	[Test]
	public void IndexPlanHasCorrectSteps() =>
		BootstrapPlans.Index().Steps.Select(x => x.GetType()).Should()
			.Equal(typeof(ComponentTemplateStep), typeof(IndexTemplateStep), typeof(IndexMappingPatchStep));

	[Test]
	public void IndexWithIlmHasIlmAndComponentAndTemplateSteps() =>
		BootstrapPlans.IndexWithIlm("7-days").Steps.Select(x => x.GetType()).Should()
			.Equal(typeof(IlmPolicyStep), typeof(ComponentTemplateStep), typeof(IndexTemplateStep), typeof(IndexMappingPatchStep));

	[Test]
	public void NonePlanHasNoSteps() => BootstrapPlans.None().Steps.Should().BeEmpty();

	// --- The order of the steps is checked by what they require ---

	[Test]
	public void AnIndexTemplateStepBeforeTheComponentTemplatesIsRefused()
	{
		var act = () => StepPlan.Create(BootstrapKeys.Available, [new IndexTemplateStep(), new ComponentTemplateStep()]);

		act.Should().Throw<ArgumentException>().WithMessage("*channel hash*");
	}

	[Test]
	public void TheOrderOfTheIlmPolicyAndTheComponentTemplatesIsFree()
	{
		var plan = StepPlan.Create(BootstrapKeys.Available, [new IlmPolicyStep("policy", null, null), new ComponentTemplateStep("policy"), new DataStreamTemplateStep("30d")]);

		plan.Steps.Should().HaveCount(3);
	}

	// --- MappingVersion propagation ---

	[Test]
	public void MappingVersionFlowsThroughIndexContext()
	{
		var tc = CreateIndexContextWithMappingVersion("2.1.0");

		tc.MappingVersion.Should().Be("2.1.0");
	}

	[Test]
	public void MappingVersionFlowsThroughDataStreamContext()
	{
		var tc = CreateDataStreamContextWithMappingVersion("1.0.0");

		tc.MappingVersion.Should().Be("1.0.0");
	}

	[Test]
	public void MappingVersionDefaultsToNull()
	{
		var tc = CreateIndexContext();

		tc.MappingVersion.Should().BeNull(
			"MappingVersion is not set, so default hash-only behavior applies");
	}

	[Test]
	public void MappingVersionPreservedThroughWithNamespace()
	{
		var tc = CreateDataStreamContextWithMappingVersion("1.5.0");
		var withNs = tc.WithNamespace("production");

		withNs.MappingVersion.Should().Be("1.5.0",
			"WithNamespace should preserve MappingVersion from the original context");
	}
}
