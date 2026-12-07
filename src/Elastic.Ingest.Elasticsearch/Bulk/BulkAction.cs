// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Ingest.Elasticsearch.Serialization;

// ThrowIfNull is not available on netstandard
#pragma warning disable CA1510

namespace Elastic.Ingest.Elasticsearch.Bulk;

/// <summary>The kind of operation a <see cref="BulkAction"/> performs.</summary>
public enum BulkActionKind : byte
{
	/// <summary>Index (create or replace) the document.</summary>
	Index = 0,
	/// <summary>Create the document, failing with a 409 if it exists.</summary>
	Create,
	/// <summary>Update the document using <c>doc_as_upsert</c>.</summary>
	Update,
	/// <summary>Delete the document. No body line is written.</summary>
	Delete,
	/// <summary>Scripted upsert that only replaces the document when its hash changed.</summary>
	ScriptedHashUpsert
}

/// <summary>How Elasticsearch compares the <c>version</c> of a <see cref="BulkAction"/> with the version of the stored document.</summary>
public enum BulkVersionType : byte
{
	/// <summary>The version is the one Elasticsearch counts: the write fails when it is not the current one.</summary>
	Internal = 0,
	/// <summary>The version comes from another system: the write only succeeds when it is higher than the stored one, or there is none.</summary>
	External,
	/// <summary>Like <see cref="External"/>, and a write with an equal version succeeds too. For special cases, an equal version replaces the document.</summary>
	ExternalGte
}

/// <summary>The optional fields of an action line, kept apart so an action that sets none stays a small struct and allocates nothing.</summary>
internal sealed class BulkActionOptions
{
	public string? Routing;
	public string? Pipeline;
	public long? Version;
	public BulkVersionType VersionType;
	public long? IfSeqNo;
	public long? IfPrimaryTerm;
	public int? RetryOnConflict;
	public bool RequireDataStream;
	public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? DynamicTemplateParams;
	public bool NoUpsert;
	public bool? DetectNoop;

	public static readonly BulkActionOptions Empty = new();

	public BulkActionOptions Clone() => (BulkActionOptions)MemberwiseClone();
}

/// <summary>
/// The per document action line of a <c>_bulk</c> request.
/// <para>This is a small immutable struct: producing one per item does not allocate. The <c>With</c> methods that set the less common
/// fields allocate a small options object the first time one is used.</para>
/// <para>A field that Elasticsearch does not accept for the operation is refused by the <c>With</c> method that sets it, with an
/// <see cref="InvalidOperationException"/>: it would fail the item on the server, or, for a version or a sequence number, silently lose the
/// guarantee it was set for.</para>
/// </summary>
public readonly struct BulkAction
{
	private readonly object? _extra;
	private readonly BulkActionOptions? _options;

	private BulkAction(
		BulkActionKind kind,
		string? id,
		string? index,
		bool requireAlias,
		object? extra,
		bool listExecutedPipelines = false,
		BulkActionOptions? options = null
	)
	{
		Kind = kind;
		Id = id;
		IndexName = index;
		RequireAlias = requireAlias;
		ListExecutedPipelines = listExecutedPipelines;
		_extra = extra;
		_options = options;
	}

	/// <summary>The operation to perform.</summary>
	public BulkActionKind Kind { get; }

	/// <summary>The document id, when <c>null</c> Elasticsearch generates one (index/create only).</summary>
	public string? Id { get; }

	/// <summary>The target index/data stream, when <c>null</c> the request level target is used.</summary>
	public string? IndexName { get; }

	/// <summary>Require <see cref="IndexName"/> to point to an alias.</summary>
	public bool RequireAlias { get; }

	/// <summary>
	/// Ask Elasticsearch to list the ingest pipelines that ran for this document, reported as <see cref="Serialization.BulkResponseItem.ExecutedPipelines"/>
	/// when the response is asked to carry them with <see cref="Track.ExecutedPipelines"/>. Written for index and create only.
	/// </summary>
	public bool ListExecutedPipelines { get; }

	/// <summary>Dynamic templates to apply (index/create only).</summary>
	public IReadOnlyDictionary<string, string>? DynamicTemplates => _extra as IReadOnlyDictionary<string, string>;

	/// <summary>The hash information when <see cref="Kind"/> is <see cref="BulkActionKind.ScriptedHashUpsert"/>.</summary>
	public HashedBulkUpdate? HashUpdate => _extra as HashedBulkUpdate;

	/// <summary>True if this action is followed by a document line.</summary>
	public bool HasBody => Kind != BulkActionKind.Delete;

	/// <summary>The routing value that picks the shard, or <c>null</c> for the request level routing or none.</summary>
	public string? Routing => _options?.Routing;

	/// <summary>The ingest pipeline for this document, which replaces the request level pipeline (not for delete). For an update it applies to the upsert document.</summary>
	public string? Pipeline => _options?.Pipeline;

	/// <summary>The version to compare with the stored document, or <c>null</c> for none (index, create and delete only).</summary>
	public long? Version => _options?.Version;

	/// <summary>How <see cref="Version"/> is compared, <see cref="BulkVersionType.Internal"/> unless set.</summary>
	public BulkVersionType VersionType => _options?.VersionType ?? BulkVersionType.Internal;

	/// <summary>Only write when the stored document has this sequence number, or <c>null</c> for no such condition. Set together with <see cref="IfPrimaryTerm"/>.</summary>
	public long? IfSeqNo => _options?.IfSeqNo;

	/// <summary>Only write when the stored document has this primary term, or <c>null</c> for no such condition. Set together with <see cref="IfSeqNo"/>.</summary>
	public long? IfPrimaryTerm => _options?.IfPrimaryTerm;

	/// <summary>How many times Elasticsearch retries an update that hit a version conflict, or <c>null</c> for its default of none (update only).</summary>
	public int? RetryOnConflict => _options?.RetryOnConflict;

	/// <summary>Fail the item when the target is not a data stream, rather than creating a plain index (index and create only).</summary>
	public bool RequireDataStream => _options?.RequireDataStream ?? false;

	/// <summary>The parameters for the dynamic templates, per field: <c>{ "field": { "param": "value" } }</c> (index and create only).</summary>
	public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? DynamicTemplateParams => _options?.DynamicTemplateParams;

	/// <summary><c>true</c> unless <see cref="WithoutUpsert"/> was used: an update of a document that does not exist creates it (<c>doc_as_upsert</c>).</summary>
	public bool DocAsUpsert => !(_options?.NoUpsert ?? false);

	/// <summary>Whether Elasticsearch skips an update that changes nothing (<c>detect_noop</c>), or <c>null</c> for its default of skipping it (update only).</summary>
	public bool? DetectNoop => _options?.DetectNoop;

	private bool IsUpdate => Kind is BulkActionKind.Update or BulkActionKind.ScriptedHashUpsert;

	/// <summary>Index the document, replacing any existing document with the same id.</summary>
	public static BulkAction Index(string? id = null, string? index = null) => new(BulkActionKind.Index, id, index, false, null);

	/// <summary>Create the document, failing with a 409 if it exists.</summary>
	public static BulkAction Create(string? id = null, string? index = null) => new(BulkActionKind.Create, id, index, false, null);

	/// <summary>Upsert the document using <c>doc_as_upsert</c>.</summary>
	public static BulkAction Update(string id, string? index = null) => new(BulkActionKind.Update, id, index, false, null);

	/// <summary>Delete the document. No body line is written.</summary>
	public static BulkAction Delete(string id, string? index = null) => new(BulkActionKind.Delete, id, index, false, null);

	/// <summary>Scripted upsert that only replaces the document if <paramref name="update"/> hash differs from the stored one.</summary>
	public static BulkAction ScriptedHashUpsert(string id, HashedBulkUpdate update, string? index = null) =>
		new(BulkActionKind.ScriptedHashUpsert, id, index, false, update ?? throw new ArgumentNullException(nameof(update)));

	/// <summary>Returns a copy that requires the target to be an alias.</summary>
	public BulkAction WithRequireAlias() => new(Kind, Id, IndexName, true, _extra, ListExecutedPipelines, _options);

	/// <summary>Returns a copy with <paramref name="templates"/> as dynamic templates (index/create only).</summary>
	public BulkAction WithDynamicTemplates(IReadOnlyDictionary<string, string> templates) =>
		new(Kind, Id, IndexName, RequireAlias, templates, ListExecutedPipelines, _options);

	/// <summary>Returns a copy that asks Elasticsearch to list the ingest pipelines that ran for the document (index/create only).</summary>
	public BulkAction WithListExecutedPipelines() => new(Kind, Id, IndexName, RequireAlias, _extra, true, _options);

	/// <summary>Returns a copy that routes to the shard <paramref name="routing"/> picks. Any operation.</summary>
	/// <exception cref="ArgumentException">The routing is <c>null</c>, empty or whitespace.</exception>
	public BulkAction WithRouting(string routing)
	{
		if (string.IsNullOrWhiteSpace(routing))
			throw new ArgumentException("A routing value must not be empty or whitespace.", nameof(routing));
		return With(o => o.Routing = routing);
	}

	/// <summary>Returns a copy that sends the document through <paramref name="pipeline"/>, instead of the pipeline of the request. Not for delete. <c>"_none"</c> turns the default pipeline off.</summary>
	/// <exception cref="ArgumentException">The pipeline is <c>null</c>, empty or whitespace.</exception>
	/// <exception cref="InvalidOperationException">The action is a delete.</exception>
	public BulkAction WithPipeline(string pipeline)
	{
		if (string.IsNullOrWhiteSpace(pipeline))
			throw new ArgumentException("A pipeline id must not be empty or whitespace.", nameof(pipeline));
		if (Kind == BulkActionKind.Delete)
			throw Refused("a pipeline", "a delete runs no pipeline");
		return With(o => o.Pipeline = pipeline);
	}

	/// <summary>
	/// Returns a copy that only writes when the stored version compares well with <paramref name="version"/>, see <paramref name="type"/>. Index, create and delete.
	/// An update takes <see cref="WithIfSeqNo"/> instead.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The version is negative, or the type is not known.</exception>
	/// <exception cref="InvalidOperationException">The action is an update, which Elasticsearch refuses to version.</exception>
	public BulkAction WithVersion(long version, BulkVersionType type = BulkVersionType.External)
	{
		if (version < 0)
			throw new ArgumentOutOfRangeException(nameof(version), version, "A version cannot be negative.");
		if (type is < BulkVersionType.Internal or > BulkVersionType.ExternalGte)
			throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown version type.");
		if (IsUpdate)
			throw Refused("a version", "Elasticsearch does not version updates, use WithIfSeqNo");
		return With(o =>
		{
			o.Version = version;
			o.VersionType = type;
		});
	}

	/// <summary>
	/// Returns a copy that only writes when the stored document still has <paramref name="seqNo"/> and <paramref name="primaryTerm"/>: optimistic concurrency
	/// control. Read both from an earlier response with <see cref="Track.Outcome"/>. Any operation.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The sequence number is negative or the primary term below 1.</exception>
	public BulkAction WithIfSeqNo(long seqNo, long primaryTerm)
	{
		if (seqNo < 0)
			throw new ArgumentOutOfRangeException(nameof(seqNo), seqNo, "A sequence number cannot be negative.");
		if (primaryTerm < 1)
			throw new ArgumentOutOfRangeException(nameof(primaryTerm), primaryTerm, "A primary term starts at 1.");
		return With(o =>
		{
			o.IfSeqNo = seqNo;
			o.IfPrimaryTerm = primaryTerm;
		});
	}

	/// <summary>Returns a copy that lets Elasticsearch retry an update <paramref name="retries"/> times when it hits a version conflict. Update only.</summary>
	/// <exception cref="ArgumentOutOfRangeException">The number is negative.</exception>
	/// <exception cref="InvalidOperationException">The action is not an update.</exception>
	public BulkAction WithRetryOnConflict(int retries)
	{
		if (retries < 0)
			throw new ArgumentOutOfRangeException(nameof(retries), retries, "A number of retries cannot be negative.");
		if (!IsUpdate)
			throw Refused("retry_on_conflict", "only an update can conflict with itself");
		return With(o => o.RetryOnConflict = retries);
	}

	/// <summary>Returns a copy that fails when the target is not a data stream, instead of creating a plain index. Index and create only.</summary>
	/// <exception cref="InvalidOperationException">The action is an update or a delete.</exception>
	public BulkAction WithRequireDataStream()
	{
		if (Kind is not (BulkActionKind.Index or BulkActionKind.Create))
			throw Refused("require_data_stream", "data streams only take new documents");
		return With(o => o.RequireDataStream = true);
	}

	/// <summary>Returns a copy with the parameters of the dynamic templates, per field. Index and create only.</summary>
	/// <exception cref="ArgumentNullException">The parameters are <c>null</c>.</exception>
	/// <exception cref="InvalidOperationException">The action is an update or a delete.</exception>
	public BulkAction WithDynamicTemplateParams(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> parameters)
	{
		if (parameters is null)
			throw new ArgumentNullException(nameof(parameters));
		if (Kind is not (BulkActionKind.Index or BulkActionKind.Create))
			throw Refused("dynamic_template_params", "dynamic templates apply to new documents");
		return With(o => o.DynamicTemplateParams = parameters);
	}

	/// <summary>Returns a copy of an update that fails with a 404 when the document does not exist, instead of creating it from the document line.</summary>
	/// <exception cref="InvalidOperationException">The action is not <see cref="BulkActionKind.Update"/>.</exception>
	public BulkAction WithoutUpsert()
	{
		if (Kind != BulkActionKind.Update)
			throw Refused("doc_as_upsert", "only a plain update has a document line to leave the upsert out of");
		return With(o => o.NoUpsert = true);
	}

	/// <summary>Returns a copy of an update that says whether Elasticsearch skips it when it changes nothing (<c>detect_noop</c>, which defaults to skipping).</summary>
	/// <exception cref="InvalidOperationException">The action is not <see cref="BulkActionKind.Update"/>.</exception>
	public BulkAction WithDetectNoop(bool detectNoop)
	{
		if (Kind != BulkActionKind.Update)
			throw Refused("detect_noop", "only a plain update has a document line to put it in");
		return With(o => o.DetectNoop = detectNoop);
	}

	private InvalidOperationException Refused(string what, string why) => new($"{what} cannot be set on a {Kind} action: {why}.");

	private BulkAction With(Action<BulkActionOptions> set)
	{
		var options = (_options ?? BulkActionOptions.Empty).Clone();
		set(options);
		return new(Kind, Id, IndexName, RequireAlias, _extra, ListExecutedPipelines, options);
	}

	/// <summary>Converts a <see cref="BulkOperationHeader"/> into the equivalent <see cref="BulkAction"/>.</summary>
	public static BulkAction From(BulkOperationHeader header)
	{
		if (header is null)
			throw new ArgumentNullException(nameof(header));
		var action = header switch
		{
			CreateOperation c => Create(c.Id, c.Index).WithTemplatesIfAny(c.DynamicTemplates),
			IndexOperation i => Index(i.Id, i.Index).WithTemplatesIfAny(i.DynamicTemplates),
			DeleteOperation => Delete(header.Id!, header.Index),
			UpdateOperation => Update(header.Id!, header.Index),
			ScriptedHashUpdateOperation s => ScriptedHashUpsert(s.Id!, s.UpdateInformation, s.Index),
			_ => throw new ArgumentOutOfRangeException(nameof(header), header, null)
		};
		var options = header.ToOptions();
		return new(action.Kind, action.Id, action.IndexName, header.RequireAlias == true, action._extra, header.ListExecutedPipelines == true, options);
	}

	private BulkAction WithTemplatesIfAny(IReadOnlyDictionary<string, string>? templates) => templates is null ? this : WithDynamicTemplates(templates);

	/// <summary>Converts a <see cref="BulkOperationHeader"/> into the equivalent <see cref="BulkAction"/>.</summary>
	public static implicit operator BulkAction(BulkOperationHeader header) => From(header);
}
