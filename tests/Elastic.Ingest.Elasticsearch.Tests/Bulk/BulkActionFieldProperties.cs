// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Serialization;
using Elastic.Transport;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// The fields of an action line against a model written from the Elasticsearch <c>BulkRequestParser</c> (which fields each operation takes):
/// a field that applies is written once with its value, a field that does not is refused when it is set, and nothing else is on the line.
/// And the outcome of a write, read back from the response only when it was asked for.
/// </summary>
public class BulkActionFieldProperties
{
	private static readonly BulkActionKind[] Kinds = [BulkActionKind.Index, BulkActionKind.Create, BulkActionKind.Update, BulkActionKind.Delete];

	private static BulkAction Start(BulkActionKind kind) => kind switch
	{
		BulkActionKind.Index => BulkAction.Index("1"),
		BulkActionKind.Create => BulkAction.Create("1"),
		BulkActionKind.Update => BulkAction.Update("1"),
		_ => BulkAction.Delete("1")
	};

	private static readonly Gen<string> Text = Gen.OneOf("a", "tenant-1", "é日本", "with space", "a\"b", "back\\slash", "x&y=z");

	/// <summary>One field to set: where it applies, how to set it, and the property it makes on the line.</summary>
	private sealed record Field(string Name, Func<BulkActionKind, bool> Applies, Func<BulkAction, BulkAction> Set, string Expected);

	private static readonly Gen<Field> Fields = Gen.OneOf(
		Text.Select(v => new Field("routing", _ => true, a => a.WithRouting(v), "\"routing\":" + JsonSerializer.Serialize(v))),
		Text.Select(v => new Field("pipeline", k => k != BulkActionKind.Delete, a => a.WithPipeline(v), "\"pipeline\":" + JsonSerializer.Serialize(v))),
		Gen.Long[0, 1L << 50].Select(v => new Field("version", k => k != BulkActionKind.Update, a => a.WithVersion(v), "\"version\":" + v + ",\"version_type\":\"external\"")),
		Gen.Long[0, 1L << 50].Select(v => new Field("version_gte", k => k != BulkActionKind.Update, a => a.WithVersion(v, BulkVersionType.ExternalGte), "\"version\":" + v + ",\"version_type\":\"external_gte\"")),
		Gen.Long[0, 1L << 50].Select(v => new Field("version_internal", k => k != BulkActionKind.Update, a => a.WithVersion(v, BulkVersionType.Internal), "\"version\":" + v)),
		Gen.Select(Gen.Long[0, 1L << 50], Gen.Long[1, 1L << 20]).Select((s, t) => new Field("if_seq_no", _ => true, a => a.WithIfSeqNo(s, t), "\"if_seq_no\":" + s + ",\"if_primary_term\":" + t)),
		Gen.Int[0, 100].Select(v => new Field("retry_on_conflict", k => k == BulkActionKind.Update, a => a.WithRetryOnConflict(v), "\"retry_on_conflict\":" + v)),
		Gen.Const(new Field("require_data_stream", k => k is BulkActionKind.Index or BulkActionKind.Create, a => a.WithRequireDataStream(), "\"require_data_stream\":true")),
		Gen.Const(new Field("dynamic_template_params", k => k is BulkActionKind.Index or BulkActionKind.Create,
			a => a.WithDynamicTemplateParams(new Dictionary<string, IReadOnlyDictionary<string, string>> { ["f"] = new Dictionary<string, string> { ["p"] = "v" } }),
			"\"dynamic_template_params\":{\"f\":{\"p\":\"v\"}}")));

	private static string Compact(string json)
	{
		using var doc = JsonDocument.Parse(json);
		return JsonSerializer.Serialize(doc.RootElement);
	}

	/// <summary>The action line of one action, as the sender writes it.</summary>
	private static async Task<JsonElement> ActionLineAsync(BulkAction action)
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		var sender = new BulkSender<(BulkAction, Doc), Doc>(new BulkSenderOptions<(BulkAction, Doc), Doc>
		{
			Transport = t.Transport, BodyTypeInfo = BulkTestContext.Default.Doc, Action = static x => x.Item1, Body = static x => x.Item2, Target = "t"
		});
		await sender.SendAsync([(action, new Doc("1", "n", 1))]);
		var firstLine = Encoding.UTF8.GetString(t.Requests.Single().Body).Split('\n')[0];
		return JsonDocument.Parse(firstLine).RootElement.Clone();
	}

	[Test]
	public async Task AFieldThatAppliesIsWrittenOnceAndOneThatDoesNotIsRefused()
	{
		await Gen.Select(Gen.OneOf(Kinds), Fields.List[0, 4]).SampleAsync(async x =>
		{
			var (kind, fields) = x;
			var action = Start(kind);
			var written = new Dictionary<string, string>();
			foreach (var field in fields)
			{
				if (!field.Applies(kind))
				{
					var set = () => field.Set(action);
					set.Should().Throw<InvalidOperationException>($"{field.Name} is not accepted on {kind}");
					continue;
				}
				action = field.Set(action);
				// setting the same field again replaces it: version, version_gte and version_internal are one field
				var key = field.Name.StartsWith("version", StringComparison.Ordinal) ? "version" : field.Name;
				written[key] = field.Expected;
			}

			var line = await ActionLineAsync(action);
			var op = line.EnumerateObject().Single();
			op.Name.Should().Be(kind.ToString().ToLowerInvariant());
			var expected = "{\"_id\":\"1\"" + string.Concat(Order(written.Keys).Select(k => "," + written[k])) + "}";
			Compact(op.Value.GetRawText()).Should().Be(Compact(expected));
		}, iter: 300);
	}

	// the order of the writer: routing, pipeline, version, if_seq_no, retry_on_conflict, require_data_stream, dynamic_template_params
	private static readonly string[] WriterOrder = ["routing", "pipeline", "version", "if_seq_no", "retry_on_conflict", "require_data_stream", "dynamic_template_params"];

	private static IEnumerable<string> Order(IEnumerable<string> keys) => WriterOrder.Where(keys.Contains);

	[Test]
	public async Task AnUpdateSaysWhetherItUpsertsAndDetectsNoops()
	{
		await Gen.Select(Gen.Bool, Gen.OneOf<bool?>(null, true, false)).SampleAsync(async x =>
		{
			var (noUpsert, noop) = x;
			var action = BulkAction.Update("1");
			if (noUpsert) action = action.WithoutUpsert();
			if (noop is { } n) action = action.WithDetectNoop(n);

			var t = ScriptedTransport.AlwaysSucceeds();
			var sender = new BulkSender<(BulkAction, Doc), Doc>(new BulkSenderOptions<(BulkAction, Doc), Doc>
			{
				Transport = t.Transport, BodyTypeInfo = BulkTestContext.Default.Doc, Action = static x => x.Item1, Body = static x => x.Item2, Target = "t"
			});
			await sender.SendAsync([(action, new Doc("1", "n", 1))]);
			var secondLine = Encoding.UTF8.GetString(t.Requests.Single().Body).Split('\n')[1];
			using var doc = JsonDocument.Parse(secondLine);
			var root = doc.RootElement;
			root.TryGetProperty("doc_as_upsert", out var upsert).Should().Be(!noUpsert, "an update upserts unless it was told not to");
			if (!noUpsert) upsert.GetBoolean().Should().BeTrue();
			root.TryGetProperty("detect_noop", out var detect).Should().Be(noop is not null);
			if (noop is { } expected) detect.GetBoolean().Should().Be(expected);
			root.GetProperty("doc").GetProperty("Id").GetString().Should().Be("1");
		}, iter: 60);

		var onIndex = () => BulkAction.Index("1").WithoutUpsert();
		onIndex.Should().Throw<InvalidOperationException>();
		var noopOnDelete = () => BulkAction.Delete("1").WithDetectNoop(true);
		noopOnDelete.Should().Throw<InvalidOperationException>();
	}

	[Test]
	public void ValuesElasticsearchWouldRefuseAreRefusedBeforeTheyAreSent()
	{
		var index = BulkAction.Index("1");
		foreach (var act in new Action[]
		{
			() => index.WithRouting(""),
			() => index.WithRouting(" "),
			() => index.WithPipeline(""),
			() => index.WithVersion(-1),
			() => index.WithVersion(1, (BulkVersionType)9),
			() => index.WithIfSeqNo(-1, 1),
			() => index.WithIfSeqNo(0, 0),
			() => BulkAction.Update("1").WithRetryOnConflict(-1),
			() => index.WithDynamicTemplateParams(null!)
		})
			act.Should().Throw<ArgumentException>();

		// the others of the documented value ranges are fine
		new Func<BulkAction>(() => index.WithVersion(0).WithIfSeqNo(0, 1)).Should().NotThrow();
	}

	[Test]
	public async Task TheHeaderAndTheActionWriteTheSameLine()
	{
		BulkOperationHeader[] headers =
		[
			new IndexOperation { Id = "1", Index = "t", Routing = "r", Pipeline = "p", Version = 3, VersionType = BulkVersionType.External, IfSeqNo = 4, IfPrimaryTerm = 5, RequireDataStream = true },
			new CreateOperation { Id = "1", Index = "t", Routing = "r", Pipeline = "p" },
			new UpdateOperation { Id = "1", Index = "t", Routing = "r", RetryOnConflict = 2, IfSeqNo = 4, IfPrimaryTerm = 5 },
			new DeleteOperation { Id = "1", Index = "t", Routing = "r", Version = 7, VersionType = BulkVersionType.ExternalGte }
		];
		foreach (var header in headers)
		{
			var viaHeader = JsonSerializer.Serialize(header, header.GetType(), IngestChannelStatics.SerializerOptions);
			var viaAction = (await ActionLineAsync(BulkAction.From(header))).GetRawText();
			Compact(viaHeader).Should().Be(Compact(viaAction));
		}
	}

	// ---- the outcome of a write ----

	private static JsonElement Item(string json) => JsonDocument.Parse(json).RootElement;

	private static BulkResponseItem[] Read(string items)
	{
		var transport = new DistributedTransport(new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")),
			new InMemoryRequestInvoker(Encoding.UTF8.GetBytes("{\"items\":[" + items + "]}"))));
		return transport.Request<BulkResponse>(Elastic.Transport.HttpMethod.POST, "_bulk", PostData.String("")).Items.ToArray();
	}

	[Test]
	public async Task TheOutcomeIsReadWhenTheSequenceNumberIsThereAndNotOtherwise()
	{
		var results = Gen.OneOf("created", "updated", "deleted", "not_found", "noop", "something_new");
		await Gen.Select(Gen.OneOf("index", "create", "update", "delete"), results, Gen.Long[1, 1L << 40], Gen.Long[0, 1L << 40], Gen.Long[1, 1L << 20], Gen.Bool)
			.SampleAsync(x =>
			{
				var (action, result, version, seqNo, term, withSeqNo) = x;
				var shards = "\"_shards\":{\"total\":2,\"successful\":1,\"failed\":0}";
				var body = $"{{\"{action}\":{{\"result\":\"{result}\",\"_version\":{version},{shards}{(withSeqNo ? $",\"_seq_no\":{seqNo},\"_primary_term\":{term}" : "")},\"status\":200}}}}";
				var item = Read(body).Single();

				item.Status.Should().Be(200);
				item.Action.Should().Be(action);
				if (withSeqNo)
				{
					item.Result.Should().Be(result);
					item.Version.Should().Be(version);
					item.SeqNo.Should().Be(seqNo);
					item.PrimaryTerm.Should().Be(term);
				}
				else
				{
					item.Result.Should().BeNull("the result is only kept for a request that asked for the outcome");
					item.Version.Should().BeNull();
					item.SeqNo.Should().BeNull();
					item.PrimaryTerm.Should().BeNull();
					Read(body).Single().Should().BeSameAs(item, "an item without per item state is shared");
				}
				return Task.CompletedTask;
			}, iter: 300);
	}

	[Test]
	public async Task AnOutcomeSurvivesBeingWrittenAndReadAgain()
	{
		await Gen.Select(Gen.Long[1, 1L << 40], Gen.Long[0, 1L << 40], Gen.Long[1, 1L << 20], Gen.OneOf("created", "updated")).SampleAsync(x =>
		{
			var (version, seqNo, term, result) = x;
			var item = Read($"{{\"index\":{{\"result\":\"{result}\",\"_version\":{version},\"_seq_no\":{seqNo},\"_primary_term\":{term},\"status\":201}}}}").Single();
			var json = JsonSerializer.Serialize(item, IngestChannelStatics.SerializerOptions);
			var again = Read(json).Single();
			again.Result.Should().Be(result);
			again.Version.Should().Be(version);
			again.SeqNo.Should().Be(seqNo);
			again.PrimaryTerm.Should().Be(term);
			return Task.CompletedTask;
		}, iter: 100);
	}

	[Test]
	public async Task TheSenderAsksForTheSequenceNumberAndThePrimaryTermAndReportsTheOutcome()
	{
		var t = new ScriptedTransport((_, _) => ScriptedResponse.Raw(
			"{\"errors\":false,\"items\":[{\"index\":{\"result\":\"created\",\"_version\":1,\"_seq_no\":9,\"_primary_term\":2,\"status\":201}}]}"));
		var sender = new BulkSender<(BulkAction, Doc), Doc>(new BulkSenderOptions<(BulkAction, Doc), Doc>
		{
			Transport = t.Transport, BodyTypeInfo = BulkTestContext.Default.Doc, Action = static x => x.Item1, Body = static x => x.Item2, ReturnItemIdentity = Track.Outcome
		});
		var response = await sender.SendAsync([(BulkAction.Index("1"), new Doc("1", "n", 1))]);

		t.Requests.Single().PathAndQuery.Should().Contain("items.*._seq_no").And.Contain("items.*._primary_term");
		var item = response.Items.Single();
		(item.Result, item.Version, item.SeqNo, item.PrimaryTerm).Should().Be(("created", (long?)1, (long?)9, (long?)2));
	}
}
