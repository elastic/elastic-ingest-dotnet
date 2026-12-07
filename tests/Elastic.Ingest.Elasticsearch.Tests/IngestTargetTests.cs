// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Mapping;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests;

/// <summary>What a target says about the URL, the refresh targets and the bulk operation header, over generated documents and hashes.</summary>
public class IngestTargetTests
{
	private const string Bulk = "_bulk?filter_path=errors";

	private sealed record Doc(string? Id, string? Hash);

	private static ElasticsearchTypeContext Context(bool withId, bool withHash) => new(
		() => "{}", () => "{}", () => "{}", "hash", "settings-hash", "mappings-hash",
		new IndexStrategy { WriteTarget = "docs" },
		new SearchStrategy(),
		EntityTarget.Index,
		GetId: withId ? static o => ((Doc)o).Id : null,
		GetContentHash: withHash ? static o => ((Doc)o).Hash : null,
		ContentHashFieldName: "doc_hash",
		MappedType: typeof(Doc));

	private static readonly Gen<string?> OptionalText = Gen.String[Gen.Char.AlphaNumeric, 1, 8].Null();

	[Test]
	public void ADataStreamTargetCreatesEveryDocumentWithoutAnIndexName() =>
		Gen.Select(OptionalText, OptionalText, Gen.String[Gen.Char.AlphaNumeric, 0, 8]).Sample((id, hash, channelHash) =>
		{
			var target = IngestTarget.ForDataStream<Doc>("logs-app-default", Bulk);

			target.BulkUrl.Should().Be($"logs-app-default/{Bulk}");
			target.RefreshTargets.Should().Be("logs-app-default");
			var action = target.CreateBulkOperationHeader(new Doc(id, hash), channelHash);
			action.Kind.Should().Be(BulkActionKind.Create);
			action.Id.Should().BeNull();
			action.IndexName.Should().BeNull();
		}, iter: 100);

	[Test]
	[Arguments(WiredStreamIngestEndpoint.Logs, "logs")]
	[Arguments(WiredStreamIngestEndpoint.LogsEcs, "logs.ecs")]
	[Arguments(WiredStreamIngestEndpoint.LogsOtel, "logs.otel")]
	public void AWiredStreamTargetWritesThroughTheBulkPathOfItsEndpoint(WiredStreamIngestEndpoint endpoint, string prefix)
	{
		var target = IngestTarget.ForWiredStream<Doc>(Bulk, endpoint);

		target.BulkUrl.Should().Be($"{prefix}/{Bulk}");
		target.RefreshTargets.Should().Be(prefix);
		target.CreateBulkOperationHeader(new Doc("1", "h"), "c").Kind.Should().Be(BulkActionKind.Create);
	}

	[Test]
	public void AnIndexTargetIndexesADocumentWithAnIdAndCreatesOneWithout() =>
		Gen.Select(OptionalText, Gen.Bool).Sample((id, hasId) =>
		{
			var target = IngestTarget.ForIndex<Doc>(Context(hasId, withHash: false), "docs", Bulk);

			target.BulkUrl.Should().Be($"docs/{Bulk}", "a fixed index name goes into the URL");
			target.RefreshTargets.Should().Be("docs");
			var action = target.CreateBulkOperationHeader(new Doc(id, "h"), "channel");
			action.IndexName.Should().BeNull("the URL carries the index");
			if (hasId && !string.IsNullOrWhiteSpace(id))
			{
				action.Kind.Should().Be(BulkActionKind.Index);
				action.Id.Should().Be(id);
			}
			else
			{
				action.Kind.Should().Be(BulkActionKind.Create);
				action.Id.Should().BeNull();
			}
		}, iter: 100);

	[Test]
	public void AnIndexTargetWithAFormatPutsTheIndexNameOnTheOperationAndRefreshesAWildcard()
	{
		var target = IngestTarget.ForIndex<Doc>(Context(withId: true, withHash: false), "docs-{0:yyyy.MM.dd}", Bulk);

		target.BulkUrl.Should().Be(Bulk);
		target.RefreshTargets.Should().Be("docs-*");
		var action = target.CreateBulkOperationHeader(new Doc("1", null), "c");
		action.IndexName.Should().StartWith("docs-");
	}

	[Test]
	public void ADocumentWithAContentHashIsWrittenWithTheScriptedHashUpsertOfTheCombinedHash() =>
		Gen.Select(Gen.String[Gen.Char.AlphaNumeric, 1, 8], Gen.String[Gen.Char.AlphaNumeric, 1, 8], Gen.String[Gen.Char.AlphaNumeric, 1, 8]).Sample((id, hash, channelHash) =>
		{
			var target = IngestTarget.ForIndex<Doc>(Context(withId: true, withHash: true), "docs", Bulk);

			var action = target.CreateBulkOperationHeader(new Doc(id, hash), channelHash);

			action.Kind.Should().Be(BulkActionKind.ScriptedHashUpsert);
			action.Id.Should().Be(id);
			action.HashUpdate!.Field.Should().Be("doc_hash");
			action.HashUpdate.Hash.Should().Be(HashedBulkUpdate.CreateHash(channelHash, hash));
			action.HashUpdate.UpdateScript.Should().BeNull("without a hash update a match changes nothing");
		}, iter: 100);

	[Test]
	public void TheHashUpdateOfTheCallerDecidesWhatAMatchDoes()
	{
		var target = IngestTarget.ForIndex<Doc>(Context(withId: true, withHash: true), "docs", Bulk);

		var action = target.CreateBulkOperationHeader(new Doc("1", "h"), "c", (field, hash) => new HashedBulkUpdate(field, hash, "ctx._source.x = 1", null));

		action.HashUpdate!.UpdateScript.Should().Be("ctx._source.x = 1");
		action.HashUpdate.Hash.Should().Be(HashedBulkUpdate.CreateHash("c", "h"));
	}

	[Test]
	public void WithoutAChannelHashADocumentIsNotHashUpserted()
	{
		var target = IngestTarget.ForIndex<Doc>(Context(withId: true, withHash: true), "docs", Bulk);

		target.CreateBulkOperationHeader(new Doc("1", "h"), "").Kind.Should().Be(BulkActionKind.Index);
	}
}
