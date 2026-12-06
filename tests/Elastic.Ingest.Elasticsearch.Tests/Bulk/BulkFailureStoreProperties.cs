// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Serialization;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// <c>failure_store</c> of every response item (docs/channels/bulk-sender.md, "Generated ids and resolved indices"): requested with
/// <see cref="Track.FailureStore"/>, read as the status the server reported, and <see cref="BulkFailureStoreStatus.NotReported"/> when it said nothing.
/// </summary>
public class BulkFailureStoreProperties
{
	private static readonly Gen<string> Stores = Gen.OneOfConst<string>(null, null, "used", "failed", "not_enabled", "something_new", "USED", "");
	private static readonly Gen<int> Statuses = Gen.OneOfConst(200, 201, 400, 409, 500);

	/// <summary>The status the documentation gives each value the server can send.</summary>
	private static BulkFailureStoreStatus Expected(string store) => store switch
	{
		null => BulkFailureStoreStatus.NotReported,
		"used" => BulkFailureStoreStatus.Used,
		"failed" => BulkFailureStoreStatus.Failed,
		"not_enabled" => BulkFailureStoreStatus.NotEnabled,
		_ => BulkFailureStoreStatus.Unknown
	};

	private static BulkSender<(BulkAction, Doc), Doc> Sender(ScriptedTransport t, Track track) =>
		new(new BulkSenderOptions<(BulkAction, Doc), Doc>
		{
			Transport = t.Transport, BodyTypeInfo = BulkTestContext.Default.Doc, Action = static x => x.Item1, Body = static x => x.Item2, ReturnItemIdentity = track
		});

	private static (BulkAction, Doc)[] Items(int n) => Enumerable.Range(0, n).Select(i => (BulkAction.Index("id" + i), new Doc("id" + i, "n", i))).ToArray();

	[Test]
	public async Task EveryItemReportsTheStatusTheServerGaveItWhenItWasRequested()
	{
		await Gen.Select(Statuses, Stores).List[1, 25].SampleAsync(async list =>
		{
			var statuses = list.Select(x => x.Item1).ToArray();
			var stores = list.Select(x => x.Item2).ToArray();
			var t = new ScriptedTransport((_, _) => ScriptedResponse.Items(statuses).WithFailureStores(stores));
			var response = await Sender(t, Track.FailureStore).SendAsync(Items(list.Count));

			t.Requests.Single().PathAndQuery.Should().Contain("items.*.failure_store");
			response.Items.Select(i => i.FailureStore).Should().Equal(stores.Select(Expected), "item i reports the status the server gave item i");
			response.Items.Select(i => i.Status).Should().Equal(statuses, "reading the status must not disturb the fields around it");
		}, iter: 200);
	}

	[Test]
	public async Task NothingIsReportedWhenItWasNotRequestedAndTheRequestDoesNotAskForIt()
	{
		await Gen.Select(Statuses, Stores).List[1, 25].SampleAsync(async list =>
		{
			var t = new ScriptedTransport((_, _) => ScriptedResponse.Items(list.Select(x => x.Item1).ToArray()).WithFailureStores(list.Select(x => x.Item2).ToArray()));
			var response = await Sender(t, Track.Id | Track.Index).SendAsync(Items(list.Count));

			t.Requests.Single().PathAndQuery.Should().NotContain("failure_store");
			response.Items.Should().OnlyContain(i => i.FailureStore == BulkFailureStoreStatus.NotReported);
		}, iter: 100);
	}

	[Test]
	public async Task AnItemWithAStatusIsNeverTheSharedInstanceOfASuccess()
	{
		var t = new ScriptedTransport((_, _) => ScriptedResponse.Items(201, 201, 201).WithFailureStores("used", null, "used"));
		var items = (await Sender(t, Track.FailureStore).SendAsync(Items(3))).Items.ToArray();

		items[1].FailureStore.Should().Be(BulkFailureStoreStatus.NotReported);
		items[0].Should().NotBeSameAs(items[1]);
		items[0].FailureStore.Should().Be(BulkFailureStoreStatus.Used);
		items[2].FailureStore.Should().Be(BulkFailureStoreStatus.Used, "a shared item must never leak a status into the item after it");
	}

	[Test]
	public async Task TheParserReadsTheStatusWhateverTheRequestAskedFor()
	{
		const string body = "{\"errors\":true,\"items\":["
			+ "{\"index\":{\"_index\":\"x\",\"status\":429,\"failure_store\":\"failed\",\"error\":{\"type\":\"t\",\"reason\":\"r\"}}},"
			+ "{\"index\":{\"status\":201,\"failure_store\":null}},"
			+ "{\"index\":{\"_index\":\"y\",\"status\":201,\"failure_store\":{\"status\":999,\"_index\":\"bogus\",\"error\":{\"type\":\"nested\"}}}},"
			+ "{\"index\":{\"status\":500,\"failure_store\":7,\"error\":{\"type\":\"t2\",\"reason\":\"r2\"}}}]}";
		var t = new ScriptedTransport((_, _) => ScriptedResponse.Raw(body));
		var items = (await Sender(t, Track.None).SendAsync(Items(4))).Items.ToArray();

		items.Select(i => i.FailureStore).Should().Equal(BulkFailureStoreStatus.Failed, BulkFailureStoreStatus.NotReported, BulkFailureStoreStatus.NotReported, BulkFailureStoreStatus.NotReported);
		items.Select(i => i.Status).Should().Equal(429, 201, 201, 500);
		items[2].Index.Should().Be("y", "the parser steps over an object it did not expect, so the fields inside it are never taken for the item's own");
		items[2].Error.Should().BeNull();
		items[3].Error.Should().NotBeNull("the error after a value of an unexpected type is still read");
	}
}
