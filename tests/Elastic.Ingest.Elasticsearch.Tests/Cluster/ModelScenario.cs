// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Elastic.Mapping;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>A document that carries what the sync orchestrators stamp on it and what a content hash is made of.</summary>
public sealed class ModelDocument
{
	[JsonPropertyName("id")] public string Id { get; set; } = "";
	[JsonPropertyName("content")] public string Content { get; set; } = "";
	[JsonPropertyName("batch_index_date")] public DateTimeOffset BatchIndexDate { get; set; }
	[JsonPropertyName("last_updated")] public DateTimeOffset LastUpdated { get; set; }
}

[JsonSerializable(typeof(ModelDocument))]
public partial class ModelContext : JsonSerializerContext;

/// <summary>The type contexts the scenarios index with.</summary>
public static class ModelScenario
{
	private static readonly string[] OwnFields = ["id:keyword", "content:text", "batch_index_date:date", "last_updated:date"];

	/// <summary>
	/// A context for <see cref="ModelDocument"/> written to <paramref name="writeTarget"/>, read through <paramref name="readAlias"/>.
	/// </summary>
	/// <param name="extraFields">Fields the mappings have besides the document's own. Another set is another schema, and so another channel hash.</param>
	/// <param name="mappingVersion">The <c>mapping_version</c> of the deployment that writes the templates</param>
	/// <param name="contentHash">Whether a document is written with the scripted hash upsert, as the primary index of a sync is</param>
	public static ElasticsearchTypeContext Context(
		string writeTarget,
		string readAlias,
		string[]? extraFields = null,
		string? mappingVersion = null,
		bool contentHash = false
	)
	{
		var fields = OwnFields.Concat(extraFields?.Select(f => f + ":keyword") ?? []);
		var mappings = "{\"properties\":{" + string.Join(",", fields.Select(f => $"\"{f.Split(':')[0]}\":{{\"type\":\"{f.Split(':')[1]}\"}}")) + "}}";
		return new ElasticsearchTypeContext(
			() => "{}", () => mappings, () => "{}", "hash", "settings-hash", "mappings-hash",
			new IndexStrategy { WriteTarget = writeTarget, DatePattern = "yyyy.MM.dd.HHmmss" },
			new SearchStrategy { ReadAlias = readAlias, Pattern = writeTarget + "-*" },
			EntityTarget.Index)
		{
			// the sync orchestrators force this on: one fixed, batch dated index per run
			IndexPatternUseBatchDate = true,
			GetId = static o => ((ModelDocument)o).Id,
			GetContentHash = contentHash ? static o => "c:" + ((ModelDocument)o).Content : null,
			MappedType = typeof(ModelDocument),
			SetBatchIndexDate = static (o, t) => ((ModelDocument)o).BatchIndexDate = t,
			SetLastUpdated = static (o, t) => ((ModelDocument)o).LastUpdated = t,
			BatchIndexDateFieldName = "batch_index_date",
			LastUpdatedFieldName = "last_updated",
			MappingVersion = mappingVersion,
		};
	}
}

/// <summary>
/// Marks a test of behaviour that is wrong today. The body asserts what is <b>right</b>: while the defect exists it fails, and the
/// marker turns that into a pass. When the defect is fixed the body passes, and the marker fails the test, so that it is removed together
/// with the fix and the test stays as the regression test.
/// </summary>
public static class KnownBug
{
	public static async Task Expect(string fixedBy, string defect, Func<Task> assertion)
	{
		try
		{
			await assertion().ConfigureAwait(false);
		}
		catch (Exception e) when (!IsModelGap(e))
		{
			return;
		}
		throw new InvalidOperationException($"Known bug '{defect}' (fixed by {fixedBy}) does not happen any more. Remove the KnownBug.Expect marker: this test is now its regression test.");
	}

	// a request the model does not know is a gap in the model, never the defect the test is about
	private static bool IsModelGap(Exception? e)
	{
		for (; e is not null; e = e.InnerException)
			if (e is NotSupportedException)
				return true;
		return false;
	}
}
