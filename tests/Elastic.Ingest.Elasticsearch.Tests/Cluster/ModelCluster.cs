// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>One request as the cluster saw it.</summary>
/// <param name="Seq">Zero based position in the request log; this is what a <see cref="ModelFault"/> is aimed at</param>
/// <param name="Method">GET, POST, ...</param>
/// <param name="PathAndQuery">The path without a leading slash, and the query string</param>
/// <param name="Body">The request body, empty for none</param>
public sealed record ModelRequest(int Seq, string Method, string PathAndQuery, string Body)
{
	public string Path => PathAndQuery.Contains('?') ? PathAndQuery[..PathAndQuery.IndexOf('?')] : PathAndQuery;

	public bool IsBulk => Path.EndsWith("_bulk", StringComparison.Ordinal);

	/// <summary>Whether the request changes what documents, aliases, indices or templates the cluster holds, as opposed to reading or refreshing.</summary>
	public bool ChangesTheCluster =>
		Method != "GET" && Method != "HEAD" && !Path.EndsWith("_refresh", StringComparison.Ordinal) && !Path.EndsWith("_search", StringComparison.Ordinal);

	/// <summary>A request that moves documents or points aliases, the ones that are only right after every document of a run arrived.</summary>
	public bool MovesData =>
		Path.Contains("_delete_by_query", StringComparison.Ordinal) || Path.Contains("_reindex", StringComparison.Ordinal) || Path.Contains("_aliases", StringComparison.Ordinal);
}

/// <summary>What goes wrong with one request.</summary>
public abstract record ModelFault
{
	/// <summary>Answer with this status and an error body, the request had no effect.</summary>
	public sealed record Status(int Code) : ModelFault;

	/// <summary>The transport throws, the request had no effect.</summary>
	public sealed record Throws : ModelFault;

	/// <summary>The request takes effect, and the answer is lost: the caller sees this status. This is what a timeout after the server did the work looks like.</summary>
	public sealed record LostAnswer(int Code = 503) : ModelFault;
}

/// <summary>
/// An in memory model of the parts of Elasticsearch that the channels and orchestrators use: templates with their <c>_meta</c>, indices that
/// are created by the first write from the matching template, mappings, aliases that move atomically, documents with the scripted hash
/// upsert, <c>_reindex</c> and <c>_delete_by_query</c> as tasks, <c>_cat/aliases</c> and <c>_resolve/index</c>.
/// <para>
/// It is a model, not Elasticsearch: where Elasticsearch behaves in a way this file does not know, the request is refused with
/// <see cref="NotSupportedException"/> so that a test fails loudly instead of passing on a guess. <b>Its answers are written from the
/// Elasticsearch documentation and the code that sends the requests, and have not yet been compared with a real cluster.</b> The
/// scenario scripts are meant to run against both, see the integration tests. The assumptions to check first:
/// <list type="bullet">
/// <item>a <c>remove</c> alias action for an alias that is not there succeeds unless <c>must_exist</c> is <c>true</c></item>
/// <item><c>_cat/aliases/{alias}</c> for an alias that does not exist answers 200 with an empty body</item>
/// <item>a write to a name that is no index and no alias creates the index from the matching template, whatever <c>action.auto_create_index</c> says</item>
/// <item>a <c>_reindex</c> into a destination that does not exist creates it</item>
/// <item>the answer of <c>GET /_index_template/{name}?filter_path=...</c> for a template without <c>_meta</c> has no <c>_meta</c> in it</item>
/// </list>
/// </para>
/// <para>
/// Every request is handled under one lock, as one atomic step. Tasks complete on the first poll: the task monitors of the library wait
/// between polls with <c>Task.Delay</c> on the real clock, so a task that needed a second poll would make a test wait five real seconds.
/// </para>
/// </summary>
public sealed partial class ModelCluster
{
	private sealed class Index
	{
		public required string Name { get; init; }
		public SortedDictionary<string, JsonObject> Docs { get; } = new(StringComparer.Ordinal);
		public SortedDictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);
	}

	private sealed record Template(string[] Patterns, string[] ComposedOf, string? Hash, string? MappingVersion, int Priority);

	private sealed record Counts(long Total = 0, long Created = 0, long Updated = 0, long Deleted = 0, long Noops = 0, long VersionConflicts = 0);

	private sealed record TaskResult(Counts Counts, JsonArray? Failures, bool IsDeleteByQuery);

	private readonly object _gate = new();
	private readonly SortedDictionary<string, Index> _indices = new(StringComparer.Ordinal);
	private readonly Dictionary<string, SortedSet<string>> _aliases = new(StringComparer.Ordinal);
	private readonly Dictionary<string, Template> _indexTemplates = new(StringComparer.Ordinal);
	private readonly Dictionary<string, JsonNode> _componentTemplates = new(StringComparer.Ordinal);
	private readonly HashSet<string> _existing = new(StringComparer.Ordinal); // ilm policies, inference endpoints
	private readonly Dictionary<string, TaskResult> _tasks = new(StringComparer.Ordinal);
	private readonly List<ModelRequest> _log = [];
	private int _taskCounter;

	public ModelCluster()
	{
		var invoker = new ModelInvoker(this);
		Transport = new DistributedTransport<TransportConfiguration>(
			new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), invoker) { DisablePings = true, DebugMode = true });
	}

	public ITransport Transport { get; }

	/// <summary>Decides, per request, whether something goes wrong with it. Set before the code under test runs.</summary>
	public Func<ModelRequest, ModelFault?>? Faults { get; set; }

	/// <summary>Decides whether a reindex or delete by query that was accepted completes with failures. It then has no effect on the documents.</summary>
	public Func<ModelRequest, bool>? TaskFails { get; set; }

	/// <summary>Whether <c>GET /_reindex/{id}</c> exists. Off, the monitor falls back to <c>/_tasks/{id}</c>, as against an older cluster.</summary>
	public bool ReindexManagementApi { get; set; }

	/// <summary>Answer <c>GET /</c> as a serverless project.</summary>
	public bool Serverless { get; set; }

	public IReadOnlyList<ModelRequest> Requests { get { lock (_gate) return _log.ToArray(); } }

	// ---- what a test can look at ------------------------------------------------------------------------------------------------

	/// <summary>The concrete indices an alias, an index name or a wildcard expression resolves to, in name order.</summary>
	public string[] IndicesOf(string expression)
	{
		lock (_gate) return Resolve(expression).Select(i => i.Name).ToArray();
	}

	/// <summary>The documents (id to source) of everything the expression resolves to.</summary>
	public SortedDictionary<string, JsonObject> DocsOf(string expression)
	{
		lock (_gate)
		{
			var all = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
			foreach (var index in Resolve(expression))
				foreach (var (id, source) in index.Docs)
					all[id] = (JsonObject)source.DeepClone();
			return all;
		}
	}

	public bool IndexExists(string name)
	{
		lock (_gate) return _indices.ContainsKey(name);
	}

	/// <summary>The aliases of an index, sorted.</summary>
	public string[] AliasesOf(string index)
	{
		lock (_gate) return _aliases.Where(a => a.Value.Contains(index)).Select(a => a.Key).OrderBy(a => a, StringComparer.Ordinal).ToArray();
	}

	public string? TemplateHash(string name)
	{
		lock (_gate) return _indexTemplates.TryGetValue(name, out var t) ? t.Hash : null;
	}

	public string? TemplateMappingVersion(string name)
	{
		lock (_gate) return _indexTemplates.TryGetValue(name, out var t) ? t.MappingVersion : null;
	}

	/// <summary>The body a component template was last put with, or <c>null</c>.</summary>
	public string? ComponentTemplateBody(string name)
	{
		lock (_gate) return _componentTemplates.TryGetValue(name, out var body) ? body.ToJsonString() : null;
	}

	/// <summary>The mapped fields of an index (field to type), or <c>null</c> when there is no such index.</summary>
	public IReadOnlyDictionary<string, string>? PropertiesOf(string index)
	{
		lock (_gate) return _indices.TryGetValue(index, out var i) ? new Dictionary<string, string>(i.Properties) : null;
	}

	public bool HasComponentTemplate(string name)
	{
		lock (_gate) return _componentTemplates.ContainsKey(name);
	}

	/// <summary>A canonical text of everything the cluster holds, two clusters hold the same when their dumps are equal.</summary>
	public string Dump()
	{
		lock (_gate)
		{
			var sb = new StringBuilder();
			foreach (var (name, t) in _indexTemplates.OrderBy(x => x.Key, StringComparer.Ordinal))
				sb.Append("template ").Append(name).Append(" hash=").Append(t.Hash).Append(" version=").Append(t.MappingVersion).Append('\n');
			foreach (var (name, index) in _indices)
			{
				sb.Append("index ").Append(name).Append(" aliases=[").AppendJoin(',', AliasesOfLocked(name)).Append("] props=[")
					.AppendJoin(',', index.Properties.Select(p => p.Key + ":" + p.Value)).Append("]\n");
				foreach (var (id, source) in index.Docs)
					sb.Append("  doc ").Append(id).Append(' ').Append(Canonical(source)).Append('\n');
			}
			return sb.ToString();
		}
	}

	private static string Canonical(JsonNode? node) => node switch
	{
		JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canonical(p.Value))) + "}",
		JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
		null => "null",
		_ => node.ToJsonString()
	};

	private string[] AliasesOfLocked(string index) =>
		_aliases.Where(a => a.Value.Contains(index)).Select(a => a.Key).OrderBy(a => a, StringComparer.Ordinal).ToArray();

	// ---- request handling -------------------------------------------------------------------------------------------------------

	private sealed record Answer(int Status, string Body = "", string ContentType = "application/json");

	private Answer Handle(string method, string pathAndQuery, string body)
	{
		lock (_gate)
		{
			var path = pathAndQuery.TrimStart('/');
			var request = new ModelRequest(_log.Count, method, path, body);
			_log.Add(request);

			var fault = Faults?.Invoke(request);
			switch (fault)
			{
				case ModelFault.Status s:
					return Error(s.Code, "injected_exception", "the request failed on purpose");
				case ModelFault.Throws:
					throw new IOException("the request failed on purpose");
			}

			var answer = Route(request);
			return fault is ModelFault.LostAnswer lost ? Error(lost.Code, "injected_exception", "the answer was lost on purpose") : answer;
		}
	}

	private static Answer Ok(string body = "{}") => new(200, body);

	private static Answer Error(int status, string type, string reason) =>
		new(status, new JsonObject { ["error"] = new JsonObject { ["type"] = type, ["reason"] = reason }, ["status"] = status }.ToJsonString());

	private static Dictionary<string, string> ParseQuery(string pathAndQuery)
	{
		var query = new Dictionary<string, string>(StringComparer.Ordinal);
		var q = pathAndQuery.IndexOf('?');
		if (q < 0) return query;
		foreach (var pair in pathAndQuery[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
		{
			var eq = pair.IndexOf('=');
			query[Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq])] = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
		}
		return query;
	}

	private Answer Route(ModelRequest r)
	{
		var segments = r.Path.Split('?')[0].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
		var query = ParseQuery(r.PathAndQuery);
		var m = r.Method;
		string Seg(int i) => segments[i];
		var n = segments.Length;

		if (n == 0 && m == "GET")
			return Ok(Serverless ? """{"version":{"number":"serverless","build_flavor":"serverless"}}""" : """{"version":{"number":"9.0.0","build_flavor":"default"}}""");

		if (n == 2 && Seg(0) == "_component_template")
			return m switch
			{
				"PUT" => PutComponentTemplate(Seg(1), r.Body),
				"HEAD" => new Answer(_componentTemplates.ContainsKey(Seg(1)) ? 200 : 404),
				_ => throw Unmodelled(r)
			};

		if (n == 2 && Seg(0) == "_index_template")
			return m switch
			{
				"PUT" => PutIndexTemplate(Seg(1), r.Body),
				"HEAD" => new Answer(_indexTemplates.ContainsKey(Seg(1)) ? 200 : 404),
				"GET" => GetIndexTemplateMeta(Seg(1)),
				_ => throw Unmodelled(r)
			};

		if (n == 2 && (Seg(0) == "_ilm" || Seg(0) == "_inference") || n == 3 && (Seg(0) == "_ilm" || Seg(0) == "_inference"))
		{
			var key = string.Join('/', segments);
			if (m == "PUT") { _existing.Add(key); return Ok("""{"acknowledged":true}"""); }
			if (m == "GET") return _existing.Contains(key) ? Ok() : Error(404, "resource_not_found_exception", key);
			throw Unmodelled(r);
		}

		if (n == 1 && Seg(0) == "_aliases" && m == "POST")
			return UpdateAliases(r.Body);

		if (n == 1 && Seg(0) == "_bulk" && m == "POST")
			return Bulk(null, r.Body, r.PathAndQuery);

		if (n == 1 && Seg(0) == "_reindex" && m == "POST")
			return StartReindex(r, r.Body);

		if (n == 2 && Seg(0) == "_reindex" && m == "GET")
			return ReindexManagementApi ? TaskStatus(Seg(1), reindexShape: true) : Error(404, "resource_not_found_exception", "no such endpoint");

		if (n == 2 && Seg(0) == "_tasks" && m == "GET")
			return TaskStatus(Seg(1), reindexShape: false);

		if (n == 3 && Seg(0) == "_cat" && Seg(1) == "aliases" && m == "GET")
			return Ok(string.Join('\n', (_aliases.TryGetValue(Seg(2), out var set) ? set : [])) + (_aliases.TryGetValue(Seg(2), out var s2) && s2.Count > 0 ? "\n" : "")) with { ContentType = "text/plain" };

		if (n == 3 && Seg(0) == "_resolve" && Seg(1) == "index" && m == "GET")
		{
			var found = Resolve(Seg(2)).Select(i => new JsonObject { ["name"] = i.Name }).ToArray();
			return Ok(new JsonObject { ["indices"] = new JsonArray(found.Select(f => (JsonNode)f).ToArray()), ["aliases"] = new JsonArray(), ["data_streams"] = new JsonArray() }.ToJsonString());
		}

		if (n == 2 && Seg(1) == "_bulk" && m == "POST")
			return Bulk(Seg(0), r.Body, r.PathAndQuery);

		if (n == 2 && Seg(1) == "_refresh" && m == "POST")
			return Resolve(Seg(0)).Count == 0 && query.GetValueOrDefault("allow_no_indices") == "false"
				? Error(404, "index_not_found_exception", Seg(0))
				: Ok("""{"_shards":{"total":1,"successful":1,"failed":0}}""");

		if (n == 2 && Seg(1) == "_search" && m == "POST")
			return Search(Seg(0), r.Body);

		if (n == 2 && Seg(1) == "_delete_by_query" && m == "POST")
			return StartDeleteByQuery(r, Seg(0), r.Body);

		if (n == 2 && Seg(1) == "_mapping")
			return m switch
			{
				"GET" => GetMapping(Seg(0)),
				"PUT" => PutMapping(Seg(0), r.Body),
				_ => throw Unmodelled(r)
			};

		if (n == 1 && !Seg(0).StartsWith('_'))
			return m switch
			{
				"HEAD" => HeadTarget(Seg(0), query),
				"PUT" => CreateIndex(Seg(0)),
				_ => throw Unmodelled(r)
			};

		throw Unmodelled(r);
	}

	private static NotSupportedException Unmodelled(ModelRequest r) =>
		new($"The model cluster does not model {r.Method} /{r.PathAndQuery}. Add it to ModelCluster, written from the Elasticsearch documentation, rather than answering it with a guess.");

	// ---- templates --------------------------------------------------------------------------------------------------------------

	private Answer PutComponentTemplate(string name, string body)
	{
		_componentTemplates[name] = JsonNode.Parse(body) ?? new JsonObject();
		return Ok("""{"acknowledged":true}""");
	}

	private Answer PutIndexTemplate(string name, string body)
	{
		var node = JsonNode.Parse(body)!.AsObject();
		var patterns = node["index_patterns"]?.AsArray().Select(p => p!.GetValue<string>()).ToArray() ?? [];
		var composed = node["composed_of"]?.AsArray().Select(p => p!.GetValue<string>()).ToArray() ?? [];
		var meta = node["_meta"] as JsonObject;
		_indexTemplates[name] = new Template(patterns, composed, meta?["hash"]?.GetValue<string>(), meta?["mapping_version"]?.GetValue<string>(), node["priority"]?.GetValue<int>() ?? 0);
		return Ok("""{"acknowledged":true}""");
	}

	private Answer GetIndexTemplateMeta(string name)
	{
		if (!_indexTemplates.TryGetValue(name, out var t))
			return Error(404, "resource_not_found_exception", name);
		var meta = new JsonObject();
		if (t.Hash is not null) meta["hash"] = t.Hash;
		if (t.MappingVersion is not null) meta["mapping_version"] = t.MappingVersion;
		// filter_path keeps only the _meta, an empty object leaves no _meta in the answer
		var template = meta.Count == 0 ? new JsonObject() : new JsonObject { ["_meta"] = meta };
		return Ok(new JsonObject { ["index_templates"] = new JsonArray(new JsonObject { ["index_template"] = template }) }.ToJsonString());
	}

	private Index CreateFromTemplates(string name)
	{
		var index = new Index { Name = name };
		var template = _indexTemplates.Values.Where(t => t.Patterns.Any(p => Glob(p, name))).OrderByDescending(t => t.Priority).FirstOrDefault();
		if (template is not null)
			foreach (var component in template.ComposedOf)
				if (_componentTemplates.TryGetValue(component, out var body) && body["template"]?["mappings"]?["properties"] is JsonObject props)
					foreach (var (field, definition) in props)
						index.Properties[field] = definition?["type"]?.GetValue<string>() ?? "object";
		_indices[name] = index;
		return index;
	}

	// ---- indices, mappings, aliases ------------------------------------------------------------------------------------------

	/// <summary>A pattern with <c>*</c> as the only wildcard, which is all the library sends.</summary>
	private static bool Glob(string pattern, string name)
	{
		var parts = pattern.Split('*');
		if (parts.Length == 1)
			return pattern == name;
		if (!name.StartsWith(parts[0], StringComparison.Ordinal) || !name.EndsWith(parts[^1], StringComparison.Ordinal) || name.Length < parts[0].Length + parts[^1].Length)
			return false;
		var at = parts[0].Length;
		var end = name.Length - parts[^1].Length;
		for (var i = 1; i < parts.Length - 1; i++)
		{
			var found = name.IndexOf(parts[i], at, end - at, StringComparison.Ordinal);
			if (found < 0)
				return false;
			at = found + parts[i].Length;
		}
		return true;
	}

	/// <summary>Index names, aliases and wildcards, separated by commas, as the concrete indices they resolve to.</summary>
	private List<Index> Resolve(string expression)
	{
		var found = new SortedDictionary<string, Index>(StringComparer.Ordinal);
		foreach (var part in expression.Split(',', StringSplitOptions.RemoveEmptyEntries))
		{
			if (part.Contains('*'))
			{
				foreach (var index in _indices.Values.Where(i => Glob(part, i.Name)))
					found[index.Name] = index;
				foreach (var (alias, members) in _aliases.Where(a => Glob(part, a.Key)))
					foreach (var member in members)
						found[member] = _indices[member];
			}
			else if (_indices.TryGetValue(part, out var concrete))
				found[concrete.Name] = concrete;
			else if (_aliases.TryGetValue(part, out var members))
				foreach (var member in members)
					found[member] = _indices[member];
		}
		return found.Values.ToList();
	}

	private Answer HeadTarget(string target, Dictionary<string, string> query)
	{
		var found = Resolve(target);
		return new Answer(found.Count > 0 || !target.Contains('*') && _aliases.ContainsKey(target) ? 200 : 404);
	}

	private Answer CreateIndex(string name)
	{
		if (_indices.ContainsKey(name) || _aliases.ContainsKey(name))
			return Error(400, "resource_already_exists_exception", name);
		CreateFromTemplates(name);
		return Ok("""{"acknowledged":true}""");
	}

	private Answer GetMapping(string target)
	{
		var found = Resolve(target);
		if (found.Count == 0)
			return Error(404, "index_not_found_exception", target);
		var result = new JsonObject();
		foreach (var index in found)
		{
			var properties = new JsonObject();
			foreach (var (field, type) in index.Properties)
				properties[field] = new JsonObject { ["type"] = type };
			result[index.Name] = new JsonObject { ["mappings"] = index.Properties.Count == 0 ? new JsonObject() : new JsonObject { ["properties"] = properties } };
		}
		return Ok(result.ToJsonString());
	}

	private Answer PutMapping(string target, string body)
	{
		var found = Resolve(target);
		if (found.Count == 0)
			return Error(404, "index_not_found_exception", target);
		var props = JsonNode.Parse(body)?["properties"] as JsonObject;
		foreach (var index in found)
			foreach (var (field, definition) in props ?? [])
			{
				var type = definition?["type"]?.GetValue<string>() ?? "object";
				if (index.Properties.TryGetValue(field, out var existing) && existing != type)
					return Error(400, "illegal_argument_exception", $"mapper [{field}] cannot be changed from type [{existing}] to [{type}]");
				index.Properties[field] = type;
			}
		return Ok("""{"acknowledged":true}""");
	}

	private Answer UpdateAliases(string body)
	{
		// atomic: every action is checked and applied to a copy, and the copy replaces the aliases only when all of them worked
		var copy = _aliases.ToDictionary(a => a.Key, a => new SortedSet<string>(a.Value, StringComparer.Ordinal), StringComparer.Ordinal);
		foreach (var action in JsonNode.Parse(body)!["actions"]!.AsArray())
		{
			var (kind, spec) = action!.AsObject().First();
			var alias = spec!["alias"]!.GetValue<string>();
			var pattern = spec["index"]!.GetValue<string>();
			var targets = _indices.Values.Where(i => Glob(pattern, i.Name)).Select(i => i.Name).ToArray();
			if (kind == "add")
			{
				if (targets.Length == 0)
					return Error(404, "index_not_found_exception", pattern);
				if (_indices.ContainsKey(alias))
					return Error(400, "invalid_alias_name_exception", alias);
				foreach (var t in targets)
					(copy.TryGetValue(alias, out var set) ? set : copy[alias] = new SortedSet<string>(StringComparer.Ordinal)).Add(t);
			}
			else if (kind == "remove")
			{
				var removed = 0;
				if (copy.TryGetValue(alias, out var set))
					foreach (var t in targets)
						if (set.Remove(t)) removed++;
				// must_exist defaults to false (Elasticsearch documentation). The library depends on it: the first run of a sync removes a search
				// alias that does not exist yet in the same request that adds it, and would never create the alias otherwise.
				if (removed == 0 && spec["must_exist"]?.GetValue<bool>() == true)
					return Error(404, "aliases_not_found_exception", $"required alias [{alias}] does not exist");
				if (copy.TryGetValue(alias, out var left) && left.Count == 0) copy.Remove(alias);
			}
			else
				throw new NotSupportedException($"alias action {kind}");
		}
		_aliases.Clear();
		foreach (var (alias, members) in copy)
			_aliases[alias] = members;
		return Ok("""{"acknowledged":true}""");
	}

	// ---- documents --------------------------------------------------------------------------------------------------------------

	/// <summary>The index a write goes to: the index itself, the single index behind an alias, or a new index.</summary>
	private (Index? Index, Answer? Failure) WriteTarget(string name)
	{
		if (_indices.TryGetValue(name, out var existing))
			return (existing, null);
		if (_aliases.TryGetValue(name, out var members))
			return members.Count == 1
				? (_indices[members.First()], null)
				: (null, Error(400, "illegal_argument_exception", $"no write index is defined for alias [{name}]"));
		return (CreateFromTemplates(name), null);
	}

	[GeneratedRegex(@"^if \(ctx\._source\.(?<field>\w+) == params\.hash \) \{ (?<match>.*) \} else \{ ctx\._source = params\.doc; ctx\._source\.\k<field> = params\.hash \} ?$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
	private static partial Regex HashScript();

	[GeneratedRegex(@"^ctx\._source\.(?<f>\w+) = params\.\k<f>$", RegexOptions.CultureInvariant)]
	private static partial Regex SetFieldScript();

	private Answer Bulk(string? target, string body, string pathAndQuery)
	{
		var filter = ParseQuery(pathAndQuery).GetValueOrDefault("filter_path") ?? "";
		var wantId = filter.Contains("items.*._id", StringComparison.Ordinal);
		var wantIndex = filter.Contains("items.*._index", StringComparison.Ordinal);

		var lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
		var items = new JsonArray();
		var errors = false;
		for (var i = 0; i < lines.Length;)
		{
			var action = JsonNode.Parse(lines[i++])!.AsObject();
			var (kind, spec) = action.First();
			var meta = spec!.AsObject();
			var id = meta["_id"]?.GetValue<string>();
			var name = meta["_index"]?.GetValue<string>() ?? target ?? throw new NotSupportedException("a bulk action without an index");
			var doc = kind == "delete" ? null : JsonNode.Parse(lines[i++])!.AsObject();

			var (index, failure) = WriteTarget(name);
			int status;
			string result;
			string? errorType = null;
			if (failure is not null)
			{
				status = failure.Status; result = "error"; errorType = "illegal_argument_exception";
			}
			else if (meta["require_alias"]?.GetValue<bool>() == true && !_aliases.ContainsKey(name))
			{
				status = 404; result = "error"; errorType = "index_not_found_exception";
			}
			else
			{
				id ??= "auto-" + Guid.NewGuid().ToString("N");
				(status, result, errorType) = Apply(index!, kind, id, doc);
			}

			var ok = status is >= 200 and < 300;
			errors |= !ok;
			var item = new JsonObject { ["status"] = status };
			if (wantId) item["_id"] = id;
			if (wantIndex) item["_index"] = index?.Name ?? name;
			if (ok) { item["result"] = result; item["_version"] = 1; }
			else item["error"] = new JsonObject { ["type"] = errorType ?? "error", ["reason"] = errorType ?? "error" };
			items.Add(new JsonObject { [kind] = item });
		}
		return Ok(new JsonObject { ["errors"] = errors, ["items"] = items }.ToJsonString());
	}

	private (int Status, string Result, string? Error) Apply(Index index, string kind, string id, JsonObject? doc)
	{
		var exists = index.Docs.ContainsKey(id);
		switch (kind)
		{
			case "index":
				index.Docs[id] = doc!;
				return (exists ? 200 : 201, exists ? "updated" : "created", null);
			case "create":
				if (exists) return (409, "error", "version_conflict_engine_exception");
				index.Docs[id] = doc!;
				return (201, "created", null);
			case "delete":
				return index.Docs.Remove(id) ? (200, "deleted", null) : (404, "not_found", null);
			case "update":
				if (doc!["script"] is JsonObject script)
					return ScriptedUpsert(index, id, exists, script);
				if (doc["doc_as_upsert"]?.GetValue<bool>() == true || exists)
				{
					var merged = exists ? index.Docs[id] : new JsonObject();
					foreach (var (k, v) in (JsonObject)doc["doc"]!)
						merged[k] = v?.DeepClone();
					index.Docs[id] = merged;
					return (exists ? 200 : 201, exists ? "updated" : "created", null);
				}
				return (404, "error", "document_missing_exception");
			default:
				throw new NotSupportedException($"bulk action {kind}");
		}
	}

	/// <summary>The scripted hash upsert of <c>IngestChannelStatics</c>: replace the document when its hash differs, otherwise run the match script.</summary>
	private (int Status, string Result, string? Error) ScriptedUpsert(Index index, string id, bool exists, JsonObject script)
	{
		var source = script["source"]!.GetValue<string>();
		var parameters = script["params"]!.AsObject();
		var hash = parameters["hash"]!.GetValue<string>();
		var parsed = HashScript().Match(source);
		if (!parsed.Success)
			throw new NotSupportedException($"update script: {source}");
		var field = parsed.Groups["field"].Value;
		var match = parsed.Groups["match"].Value;

		var current = exists ? index.Docs[id] : new JsonObject();
		if (current[field]?.GetValue<string>() == hash)
		{
			if (match == "ctx.op = 'noop'")
				return (200, "noop", null);
			if (match == "ctx._source = params.doc; ctx._source." + field + " = params.hash")
			{
				var replaced = (JsonObject)parameters["doc"]!.DeepClone();
				replaced[field] = hash;
				index.Docs[id] = replaced;
				return (200, "updated", null);
			}
			var set = SetFieldScript().Match(match);
			if (!set.Success)
				throw new NotSupportedException($"update match script: {match}");
			current[set.Groups["f"].Value] = parameters[set.Groups["f"].Value]!.DeepClone();
			return (200, "updated", null);
		}

		var doc = (JsonObject)parameters["doc"]!.DeepClone();
		doc[field] = hash;
		index.Docs[id] = doc;
		return (exists ? 200 : 201, exists ? "updated" : "created", null);
	}

	// ---- queries and tasks ------------------------------------------------------------------------------------------------------

	private static Func<JsonObject, bool> Compile(JsonNode? query)
	{
		if (query is null || query["match_all"] is not null)
			return _ => true;
		if (query["range"] is JsonObject range)
		{
			var (field, spec) = range.First();
			var (op, bound) = ((JsonObject)spec!).First();
			var limit = DateTimeOffset.Parse(bound!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
			return doc => doc[field]?.GetValue<string>() is { } text
				&& DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture) is var value
				&& op switch { "gt" => value > limit, "gte" => value >= limit, "lt" => value < limit, "lte" => value <= limit, _ => throw new NotSupportedException($"range {op}") };
		}
		throw new NotSupportedException($"query {query.ToJsonString()}");
	}

	private Answer Search(string target, string body)
	{
		var found = Resolve(target);
		if (found.Count == 0)
			return Error(404, "index_not_found_exception", target);
		var aggs = JsonNode.Parse(body)?["aggs"] as JsonObject ?? throw new NotSupportedException("a search other than an aggregation");
		var (name, aggregation) = aggs.First();
		var field = aggregation?["max"]?["field"]?.GetValue<string>() ?? throw new NotSupportedException("an aggregation other than max");
		var values = found.SelectMany(i => i.Docs.Values).Select(d => d[field]?.GetValue<string>()).Where(v => v is not null)
			.Select(v => DateTimeOffset.Parse(v!, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
		var result = values.Length == 0
			? new JsonObject { ["value"] = null }
			: new JsonObject { ["value"] = values.Max().ToUnixTimeMilliseconds(), ["value_as_string"] = values.Max().ToString("o") };
		return Ok(new JsonObject { ["aggregations"] = new JsonObject { [name] = result } }.ToJsonString());
	}

	private Answer StartDeleteByQuery(ModelRequest request, string target, string body)
	{
		var found = Resolve(target);
		if (found.Count == 0)
			return Error(404, "index_not_found_exception", target);
		var matches = Compile(JsonNode.Parse(body)?["query"]);
		var counts = new Counts();
		var fails = TaskFails?.Invoke(request) == true;
		foreach (var index in found)
			foreach (var id in index.Docs.Where(d => matches(d.Value)).Select(d => d.Key).ToArray())
			{
				counts = counts with { Total = counts.Total + 1, Deleted = counts.Deleted + (fails ? 0 : 1) };
				if (!fails) index.Docs.Remove(id);
			}
		return NewTask(new TaskResult(counts, fails ? Failures("deleting") : null, true));
	}

	private Answer StartReindex(ModelRequest request, string body)
	{
		var json = JsonNode.Parse(body)!;
		var source = json["source"]!["index"]!.GetValue<string>();
		var destName = json["dest"]!["index"]!.GetValue<string>();
		var create = json["dest"]!["op_type"]?.GetValue<string>() == "create";
		var deletes = json["script"]?["source"]?.GetValue<string>() == "ctx.op = 'delete'";
		if (json["script"] is not null && !deletes)
			throw new NotSupportedException($"reindex script {json["script"]!.ToJsonString()}");

		var from = Resolve(source);
		if (from.Count == 0)
			return Error(404, "index_not_found_exception", source);
		var matches = Compile(json["source"]!["query"]);
		var fails = TaskFails?.Invoke(request) == true;
		var counts = new Counts();

		var (dest, failure) = fails ? (null, null) : WriteTarget(destName);
		if (failure is not null)
			return failure;

		foreach (var doc in from.SelectMany(i => i.Docs).Where(d => matches(d.Value)).ToArray())
		{
			counts = counts with { Total = counts.Total + 1 };
			if (fails) continue;
			var exists = dest!.Docs.ContainsKey(doc.Key);
			if (deletes)
				counts = exists ? counts with { Deleted = counts.Deleted + 1 } : counts with { Noops = counts.Noops + 1 };
			if (deletes) { dest.Docs.Remove(doc.Key); continue; }
			if (create && exists) { counts = counts with { VersionConflicts = counts.VersionConflicts + 1 }; continue; }
			dest.Docs[doc.Key] = (JsonObject)doc.Value.DeepClone();
			counts = exists ? counts with { Updated = counts.Updated + 1 } : counts with { Created = counts.Created + 1 };
		}
		return NewTask(new TaskResult(counts, fails ? Failures("reindexing") : null, false));
	}

	private static JsonArray Failures(string what) =>
		new(new JsonObject { ["index"] = "model", ["id"] = "1", ["status"] = 500, ["cause"] = new JsonObject { ["type"] = "injected_exception", ["reason"] = "failed " + what + " on purpose" } });

	private Answer NewTask(TaskResult result)
	{
		var id = "model:" + ++_taskCounter;
		_tasks[id] = result;
		return Ok(new JsonObject { ["task"] = id }.ToJsonString());
	}

	private readonly Dictionary<string, int> _taskPolls = [];

	/// <summary>How many polls of a task answer that it is still running before it completes. 0: it has completed by the first.</summary>
	public int TaskPollsBeforeCompletion { get; set; }

	private Answer TaskStatus(string id, bool reindexShape)
	{
		if (!_tasks.TryGetValue(id, out var task))
			return Error(404, "resource_not_found_exception", $"task [{id}] isn't running and hasn't stored its results");
		_taskPolls[id] = _taskPolls.GetValueOrDefault(id) + 1;
		var done = _taskPolls[id] > TaskPollsBeforeCompletion;
		var c = task.Counts;
		var status = new JsonObject
		{
			["total"] = c.Total, ["created"] = c.Created, ["updated"] = c.Updated, ["deleted"] = c.Deleted, ["noops"] = c.Noops, ["version_conflicts"] = c.VersionConflicts
		};
		var response = new JsonObject();
		if (done && task.Failures is not null)
			response["failures"] = task.Failures.DeepClone();
		var result = new JsonObject { ["completed"] = done };
		if (reindexShape)
		{
			result["id"] = id; result["status"] = status; result["running_time_in_nanos"] = 1_000_000L;
		}
		else
			result["task"] = new JsonObject { ["status"] = status, ["running_time_in_nanos"] = 1_000_000L };
		if (done)
			result["response"] = response;
		return Ok(result.ToJsonString());
	}

	// ---- the transport ----------------------------------------------------------------------------------------------------------

	private sealed class ModelInvoker(ModelCluster owner) : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _inner = new();

		public ResponseFactory ResponseFactory => _inner.ResponseFactory;

		public void Dispose() { }

		public TResponse Request<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData) where TResponse : TransportResponse, new() =>
			throw new NotSupportedException("the model cluster answers async requests only");

		public async Task<TResponse> RequestAsync<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData, CancellationToken cancellationToken)
			where TResponse : TransportResponse, new()
		{
			using var ms = new MemoryStream();
			if (postData is not null)
				await postData.WriteAsync(ms, boundConfiguration.ConnectionSettings, false, cancellationToken).ConfigureAwait(false);

			var answer = owner.Handle(endpoint.Method.ToString().ToUpperInvariant(), endpoint.PathAndQuery, Encoding.UTF8.GetString(ms.ToArray()));
			// give concurrent requests a chance to interleave, as the network does
			await Task.Yield();
			return await _inner.BuildResponseAsync<TResponse>(
				endpoint, boundConfiguration, postData, cancellationToken, Encoding.UTF8.GetBytes(answer.Body), answer.Status, answer.ContentType).ConfigureAwait(false);
		}
	}
}
