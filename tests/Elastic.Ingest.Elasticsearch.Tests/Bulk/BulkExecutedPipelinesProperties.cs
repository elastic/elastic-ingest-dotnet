// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Serialization;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// <c>list_executed_pipelines</c> (docs/channels/bulk-sender.md, "Which pipelines ran"): asked for per document on the action line of an index or a
/// create, or for every item with the <c>ListExecutedPipelines</c> option, revealed with <see cref="Track.ExecutedPipelines"/>, and read back as the
/// pipelines the server listed for each item.
/// </summary>
public class BulkExecutedPipelinesProperties
{
	private enum Kind { Index, Create, Update, Delete }

	private static BulkAction Action(Kind kind, string id) => kind switch
	{
		Kind.Index => BulkAction.Index(id),
		Kind.Create => BulkAction.Create(id),
		Kind.Update => BulkAction.Update(id),
		_ => BulkAction.Delete(id)
	};

	private static BulkSender<(BulkAction, Doc), Doc> Sender(ScriptedTransport t, Track track = Track.None) =>
		new(new BulkSenderOptions<(BulkAction, Doc), Doc>
		{
			Transport = t.Transport, BodyTypeInfo = BulkTestContext.Default.Doc, Action = static x => x.Item1, Body = static x => x.Item2, ReturnItemIdentity = track
		});

	// names that would break the json if they were not escaped, and the empty one
	private static readonly Gen<string> Pipeline = Gen.OneOf("a", "logs-default-pipeline", "with \"quote\"", "back\\slash", "é日本", "", "line\nbreak", "{\"x\":1}");

	/// <summary>The model: the line asks for the pipelines exactly when the action asked and the operation is an index or a create.</summary>
	[Test]
	public async Task OnlyAnIndexOrCreateThatAskedWritesTheFlag()
	{
		await Gen.Select(Gen.Const(0).SelectMany(_ => Gen.OneOf(Kind.Index, Kind.Create, Kind.Update, Kind.Delete)), Gen.Bool, Gen.Bool).List[1, 12].SampleAsync(async list =>
		{
			var items = list.Select((x, i) => (action: x.Item2 ? Action(x.Item1, "id" + i).WithListExecutedPipelines() : Action(x.Item1, "id" + i), doc: new Doc("id" + i, "n", i))).ToArray();
			var t = ScriptedTransport.AlwaysSucceeds();
			await Sender(t).SendAsync(items);

			var actionLines = t.Requests.Single().Lines.Where(l => l.StartsWith("{\"index\":", System.StringComparison.Ordinal) || l.StartsWith("{\"create\":", System.StringComparison.Ordinal)
				|| l.StartsWith("{\"update\":", System.StringComparison.Ordinal) || l.StartsWith("{\"delete\":", System.StringComparison.Ordinal)).ToArray();
			actionLines.Length.Should().Be(list.Count);
			for (var i = 0; i < list.Count; i++)
			{
				var (kind, asked, _) = list[i];
				var writes = actionLines[i].Contains("\"list_executed_pipelines\":true", System.StringComparison.Ordinal);
				writes.Should().Be(asked && kind is Kind.Index or Kind.Create, $"{kind} asked={asked}: {actionLines[i]}");
				using var parsed = JsonDocument.Parse(actionLines[i]);
				parsed.RootElement.EnumerateObject().First().Value.GetProperty("_id").GetString().Should().Be("id" + i, "the flag must not disturb the fields around it");
			}
		}, iter: 150);
	}

	[Test]
	public void AHeaderThatAsksBecomesAnActionThatAsks()
	{
		BulkAction.From(new IndexOperation { Id = "1", ListExecutedPipelines = true }).ListExecutedPipelines.Should().BeTrue();
		BulkAction.From(new CreateOperation { Id = "1", ListExecutedPipelines = true, RequireAlias = true }).Should().Match<BulkAction>(a => a.ListExecutedPipelines && a.RequireAlias);
		BulkAction.From(new IndexOperation { Id = "1", ListExecutedPipelines = false }).ListExecutedPipelines.Should().BeFalse();
		BulkAction.From(new IndexOperation { Id = "1" }).ListExecutedPipelines.Should().BeFalse();
		BulkAction.Index("1").WithRequireAlias().WithListExecutedPipelines().WithDynamicTemplates(new Dictionary<string, string> { ["a"] = "b" })
			.Should().Match<BulkAction>(a => a.ListExecutedPipelines && a.RequireAlias && a.DynamicTemplates!.Count == 1, "every With copies what the others set");

		var serialized = JsonSerializer.Serialize(new IndexOperation { Id = "1", ListExecutedPipelines = true }, IngestSerializationContext.Default.IndexOperation);
		serialized.Should().Be("{\"index\":{\"_id\":\"1\",\"list_executed_pipelines\":true}}");
		JsonSerializer.Serialize(new DeleteOperation { Id = "1", ListExecutedPipelines = true }, IngestSerializationContext.Default.DeleteOperation)
			.Should().Be("{\"delete\":{\"_id\":\"1\"}}", "a delete has nothing to list");
	}

	[Test]
	public async Task RevealingAndAskingAreTwoSwitches()
	{
		var doc = new[] { (BulkAction.Index("1"), new Doc("1", "n", 1)) };

		var reveal = ScriptedTransport.AlwaysSucceeds();
		await Sender(reveal, Track.ExecutedPipelines).SendAsync(doc);
		reveal.Requests.Single().Query.Single(q => q.StartsWith("filter_path=", System.StringComparison.Ordinal)).Should().Contain("items.*.executed_pipelines");
		reveal.Requests.Single().PathAndQuery.Should().NotContain("list_executed_pipelines", "revealing the field does not ask for it");

		var ask = ScriptedTransport.AlwaysSucceeds();
		await new BulkSender<(BulkAction, Doc), Doc>(new BulkSenderOptions<(BulkAction, Doc), Doc>
		{
			Transport = ask.Transport, BodyTypeInfo = BulkTestContext.Default.Doc, Action = static x => x.Item1, Body = static x => x.Item2, ListExecutedPipelines = true
		}).SendAsync(doc);
		ask.Requests.Single().Query.Should().Contain("list_executed_pipelines=true");
		ask.Requests.Single().PathAndQuery.Should().NotContain("items.*.executed_pipelines", "asking for the list does not let the response carry it");

		var neither = ScriptedTransport.AlwaysSucceeds();
		await Sender(neither, Track.Id).SendAsync(doc);
		neither.Requests.Single().PathAndQuery.Should().NotContain("executed_pipelines");
	}

	/// <summary>Each item reports the list the server gave it, whatever the items around it carry.</summary>
	[Test]
	public async Task EveryItemReportsTheListTheServerGaveIt()
	{
		var lists = Gen.OneOf(Gen.Const((string[])null), Pipeline.Array[0, 4]);
		await Gen.Select(Gen.OneOf(200, 201, 400, 409), lists).List[1, 25].SampleAsync(async list =>
		{
			var body = "{\"errors\":" + (list.Any(x => x.Item1 >= 400) ? "true" : "false") + ",\"items\":[" + string.Join(",", list.Select((x, i) =>
				"{\"index\":{" + (x.Item2 is null ? "" : "\"executed_pipelines\":" + JsonSerializer.Serialize(x.Item2) + ",") + "\"status\":" + x.Item1 + (x.Item1 >= 400 ? ",\"error\":{\"type\":\"t\",\"reason\":\"r\"}" : "") + "}}")) + "]}";
			var t = new ScriptedTransport((_, _) => ScriptedResponse.Raw(body));
			var response = await Sender(t, Track.ExecutedPipelines).SendAsync(list.Select((_, i) => (BulkAction.Index("id" + i), new Doc("id" + i, "n", i))).ToArray());

			response.Items.Select(i => i.ExecutedPipelines?.ToArray()).Should().BeEquivalentTo(list.Select(x => x.Item2), o => o.WithStrictOrdering());
			response.Items.Select(i => i.Status).Should().Equal(list.Select(x => x.Item1));
		}, iter: 200);
	}

	[Test]
	public async Task AnItemWithAListIsNeverTheSharedInstanceOfASuccess()
	{
		const string body = "{\"errors\":false,\"items\":[{\"index\":{\"executed_pipelines\":[\"p\"],\"status\":201}},{\"index\":{\"status\":201}},{\"create\":{\"executed_pipelines\":[],\"status\":201}}]}";
		var t = new ScriptedTransport((_, _) => ScriptedResponse.Raw(body));
		var items = (await Sender(t, Track.ExecutedPipelines).SendAsync([
			(BulkAction.Index("1"), new Doc("1", "n", 1)), (BulkAction.Index("2"), new Doc("2", "n", 2)), (BulkAction.Create("3"), new Doc("3", "n", 3))
		])).Items.ToArray();

		items[0].ExecutedPipelines.Should().Equal("p");
		items[1].ExecutedPipelines.Should().BeNull("a shared item must never leak a list into the item after it");
		items[2].ExecutedPipelines.Should().BeEmpty();
		items[2].Should().NotBeSameAs(items[1]);
	}

	[Test]
	public async Task TheParserStepsOverAListOfAnUnexpectedShape()
	{
		const string body = "{\"errors\":false,\"items\":["
			+ "{\"index\":{\"executed_pipelines\":\"p\",\"status\":201,\"_index\":\"x\"}},"
			+ "{\"index\":{\"executed_pipelines\":[\"a\",1,{\"n\":[\"deep\"]},\"b\"],\"status\":201,\"_index\":\"y\"}},"
			+ "{\"index\":{\"executed_pipelines\":null,\"status\":500,\"error\":{\"type\":\"t\",\"reason\":\"r\"}}}]}";
		var t = new ScriptedTransport((_, _) => ScriptedResponse.Raw(body));
		var items = (await Sender(t).SendAsync([(BulkAction.Index("1"), new Doc("1", "n", 1)), (BulkAction.Index("2"), new Doc("2", "n", 2)), (BulkAction.Index("3"), new Doc("3", "n", 3))])).Items.ToArray();

		items[0].ExecutedPipelines.Should().BeNull();
		items[0].Index.Should().Be("x");
		items[1].ExecutedPipelines.Should().Equal("a", "b");
		items[1].Index.Should().Be("y");
		items[2].ExecutedPipelines.Should().BeNull();
		items[2].Error.Should().NotBeNull("the error after a null list is still read");
	}
}
