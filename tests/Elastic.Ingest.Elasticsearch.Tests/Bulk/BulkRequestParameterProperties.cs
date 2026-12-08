// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Indices;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// The query string of a <c>_bulk</c> request against a model written from the documented behaviour (docs/channels/bulk-sender.md, "Request parameters"):
/// the parameters that are set are sent, in a fixed order, each escaped so its value reads back as it was set, and the ones that are not set are not sent.
/// A sender and a channel with the same options send the same parameters.
/// </summary>
public class BulkRequestParameterProperties
{
	private const string BaseFilterPath = "errors,error,items.*.status,items.*.error,items.*.result,items.*._version";

	private static readonly Gen<Track> Tracks = Gen.Int[0, 31].Select(i => (Track)i);
	private static readonly Gen<BulkRefresh?> Refreshes = Gen.OneOf<BulkRefresh?>(null, BulkRefresh.False, BulkRefresh.True, BulkRefresh.WaitFor);
	private static readonly Gen<bool?> MaybeBool = Gen.OneOf<bool?>(null, true, false);
	private static readonly Gen<string> Targets = Gen.OneOf<string>(null, "orders", "logs-app-default", "a/b", "/x/");

	// ids that would corrupt a url if they were not escaped: separators, escapes, spaces, non ASCII, and ones that already look escaped
	private static readonly string[] Pieces = ["a", "B", "_none", "my-pipeline", " ", "&", "=", "%", "?", "#", "/", "+", ",", "é", "日本", "%41", "%2", "a b", "&require_data_stream=true"];

	private static readonly Gen<string> Pipeline = Gen.Frequency(
		(1, Gen.Const((string)null)),
		(4, Gen.OneOf(Pieces).Array[1, 6].Select(p => string.Concat(p)).Where(p => !string.IsNullOrWhiteSpace(p))));

	private static readonly Gen<string> Whitespace = Gen.OneOf(" ", "\t", "\n", " ", "  ").Array[0, 4].Select(p => string.Concat(p));

	/// <summary>The request level parameters that come after the original ones.</summary>
	private readonly record struct Extras(int? TimeoutMs, string WaitForActiveShards, string Routing, bool RequireAlias);

	private static readonly Gen<Extras> ExtrasGen = Gen.Select(
		Gen.Frequency((1, Gen.Const((int?)null)), (3, Gen.Int[1, 120_000].Select(i => (int?)i))), Gen.OneOf<string>(null, "all", "0", "1", "2", "13"), Pipeline, Gen.Bool,
		(ms, w, routing, alias) => new Extras(ms, w, routing, alias));

	/// <summary>The query string the documented behaviour asks for, one entry per parameter, in order.</summary>
	private static string[] Model(Track track, BulkRefresh? refresh, string pipeline, bool requireDataStream, bool? includeSourceOnError, bool listExecutedPipelines = false, Extras extras = default)
	{
		var query = new List<string>();
		if (refresh is { } r)
			query.Add("refresh=" + (r == BulkRefresh.WaitFor ? "wait_for" : r == BulkRefresh.True ? "true" : "false"));
		var filterPath = BaseFilterPath;
		if ((track & Track.Id) != 0) filterPath += ",items.*._id";
		if ((track & Track.Index) != 0) filterPath += ",items.*._index";
		if ((track & Track.FailureStore) != 0) filterPath += ",items.*.failure_store";
		if ((track & Track.ExecutedPipelines) != 0) filterPath += ",items.*.executed_pipelines";
		if ((track & Track.Outcome) != 0) filterPath += ",items.*._seq_no,items.*._primary_term";
		query.Add("filter_path=" + filterPath);
		if (pipeline is not null) query.Add("pipeline=" + Uri.EscapeDataString(pipeline));
		if (requireDataStream) query.Add("require_data_stream=true");
		if (includeSourceOnError is { } include) query.Add("include_source_on_error=" + (include ? "true" : "false"));
		if (listExecutedPipelines) query.Add("list_executed_pipelines=true");
		if (extras.TimeoutMs is { } ms) query.Add("timeout=" + ms + "ms");
		if (extras.WaitForActiveShards is not null) query.Add("wait_for_active_shards=" + extras.WaitForActiveShards);
		if (extras.Routing is not null) query.Add("routing=" + Uri.EscapeDataString(extras.Routing));
		if (extras.RequireAlias) query.Add("require_alias=true");
		return query.ToArray();
	}

	private static BulkSender<(BulkAction, Doc), Doc> Sender(ScriptedTransport t, Track track = Track.None, BulkRefresh? refresh = null,
		string pipeline = null, bool requireDataStream = false, bool? includeSourceOnError = null, string target = null, bool listExecutedPipelines = false, Extras extras = default) =>
		new(new BulkSenderOptions<(BulkAction, Doc), Doc>
		{
			Transport = t.Transport,
			BodyTypeInfo = BulkTestContext.Default.Doc,
			Action = static x => x.Item1,
			Body = static x => x.Item2,
			Target = target,
			Refresh = refresh,
			ReturnItemIdentity = track,
			Pipeline = pipeline,
			RequireDataStream = requireDataStream,
			IncludeSourceOnError = includeSourceOnError,
			ListExecutedPipelines = listExecutedPipelines,
			ServerTimeout = extras.TimeoutMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
			WaitForActiveShards = extras.WaitForActiveShards,
			Routing = extras.Routing,
			RequireAlias = extras.RequireAlias
		});

	private static readonly (BulkAction, Doc)[] OneItem = [(BulkAction.Index("1"), new Doc("1", "n", 1))];

	[Test]
	public async Task TheSenderSendsExactlyTheParametersTheOptionsSetAndTheirValuesReadBack()
	{
		await Gen.Select(Tracks, Refreshes, Pipeline, Gen.Bool, MaybeBool, Targets, Gen.Bool, ExtrasGen).SampleAsync(async x =>
		{
			var (track, refresh, pipeline, requireDataStream, include, target, list, extras) = x;
			var t = ScriptedTransport.AlwaysSucceeds();
			await Sender(t, track, refresh, pipeline, requireDataStream, include, target, list, extras).SendAsync(OneItem);

			var request = t.Requests.Should().ContainSingle().Subject;
			request.Path.Should().Be(target is null ? "_bulk" : target.Trim('/') + "/_bulk");
			var model = Model(track, refresh, pipeline, requireDataStream, include, list, extras);
			request.Query.Should().Equal(model, "every parameter that is set is sent once, in the documented order, and nothing else is");

			// whatever the escaping is, the value must read back as the one that was set, and an '&' in it must not start a parameter
			var sentPipeline = request.Query.SingleOrDefault(q => q.StartsWith("pipeline=", StringComparison.Ordinal));
			if (pipeline is null)
				sentPipeline.Should().BeNull();
			else
				Uri.UnescapeDataString(sentPipeline["pipeline=".Length..]).Should().Be(pipeline);
		}, iter: 400);
	}

	[Test]
	public async Task AChannelSendsTheSameParametersAsASenderWithTheSameOptions()
	{
		await Gen.Select(Tracks, Pipeline, Gen.Bool, MaybeBool, Gen.Bool, ExtrasGen).SampleAsync(async x =>
		{
			var (track, pipeline, requireDataStream, include, list, extras) = x;
			var t = ScriptedTransport.AlwaysSucceeds();
			using var channel = new IngestChannel<TestDocument>(new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>("my-index"))
			{
				BootstrapMethod = BootstrapMethod.None,
				
				ReturnItemIdentity = track,
				Pipeline = pipeline,
				RequireDataStream = requireDataStream,
				IncludeSourceOnError = include,
				ListExecutedPipelines = list,
				ServerTimeout = extras.TimeoutMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
				WaitForActiveShards = extras.WaitForActiveShards,
				Routing = extras.Routing,
				RequireAlias = extras.RequireAlias,
				BufferOptions = new BufferOptions
				{
					InboundBufferMaxSize = 1, OutboundBufferMaxSize = 1, ExportMaxConcurrency = 1, ExportMaxRetries = 0, OutboundBufferMaxLifetime = TimeSpan.FromHours(1)
				}
			});

			(await channel.WaitToWriteAsync(new TestDocument { Timestamp = DateTimeOffset.UnixEpoch }).ConfigureAwait(false)).Should().BeTrue();
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			var request = t.Requests.Should().ContainSingle().Subject;
			request.Query.Should().Equal(Model(track, null, pipeline, requireDataStream, include, list, extras));
		}, iter: 100);
	}

	[Test]
	public async Task WithNoRequestParameterSetTheUrlIsTheOneBeforeTheOptionsExisted()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		await Sender(t).SendAsync(OneItem);
		await Sender(t, target: "p").SendAsync(OneItem);

		t.Requests[0].PathAndQuery.Should().Be("_bulk?filter_path=" + BaseFilterPath);
		t.Requests[1].PathAndQuery.Should().Be("p/_bulk?filter_path=" + BaseFilterPath);
		IngestChannelStatics.DefaultBulkPathAndQuery.Should().Be("_bulk?filter_path=" + BaseFilterPath, "the public constant keeps its value");
	}

	[Test]
	public void AnEmptyOrWhitespacePipelineIsRefusedAndNullIsNot()
	{
		Whitespace.Sample(blank =>
		{
			var t = ScriptedTransport.AlwaysSucceeds();
			var sender = () => Sender(t, pipeline: blank);
			sender.Should().Throw<ArgumentException>("a blank id would send 'pipeline=' and fail every request");
			var channelOptions = () => new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>()) { Pipeline = blank };
			channelOptions.Should().Throw<ArgumentException>();
		}, iter: 100);

		var nullPipeline = () => Sender(ScriptedTransport.AlwaysSucceeds(), pipeline: null);
		nullPipeline.Should().NotThrow();
	}

	[Test]
	public void ABadServerTimeoutShardCountOrRoutingIsRefused()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		foreach (var timeout in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.FromTicks(5) })
		{
			var channel = () => new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>()) { ServerTimeout = timeout };
			channel.Should().Throw<ArgumentOutOfRangeException>();
		}
		foreach (var shards in new[] { "", "-1", "two", "ALL", "1.5", " 1" })
		{
			var channel = () => new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>()) { WaitForActiveShards = shards };
			channel.Should().Throw<ArgumentException>(shards);
		}
		var routing = () => new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>()) { Routing = "" };
		routing.Should().Throw<ArgumentException>();
	}

	[Test]
	public void OnlyKnownTrackFlagsAreAccepted()
	{
		Gen.Int[0, 255].Sample(value =>
		{
			var track = (Track)value;
			var valid = (value & ~31) == 0;
			var t = ScriptedTransport.AlwaysSucceeds();
			var sender = () => new BulkSenderOptions<(BulkAction, Doc), Doc>
			{
				Transport = t.Transport, BodyTypeInfo = BulkTestContext.Default.Doc, Action = static x => x.Item1, Body = static x => x.Item2, ReturnItemIdentity = track
			};
			var channel = () => new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>()) { ReturnItemIdentity = track };
			if (valid)
			{
				sender.Should().NotThrow();
				channel.Should().NotThrow();
			}
			else
			{
				sender.Should().Throw<ArgumentOutOfRangeException>();
				channel.Should().Throw<ArgumentOutOfRangeException>();
			}
		}, iter: 128);
	}
}
