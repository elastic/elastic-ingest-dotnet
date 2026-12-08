// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Nodes;

namespace Elastic.Mapping.Analysis.Definitions;

/// <summary>Marker interface for char filter definitions.</summary>
public interface ICharFilterDefinition
{
	/// <summary>Converts the definition to a JSON object for Elasticsearch.</summary>
	JsonObject ToJson();
}

/// <summary>A pattern_replace char filter definition.</summary>
/// <param name="Pattern">The Java regular expression whose matches are replaced.</param>
/// <param name="Replacement">The replacement text; it can refer to capture groups as <c>$1</c>. Empty removes the match.</param>
/// <param name="Flags">Java regular expression flags, separated by <c>|</c> (for example <c>CASE_INSENSITIVE|COMMENTS</c>). Omitted when null.</param>
internal sealed record PatternReplaceCharFilterDefinition(string Pattern, string Replacement = "", string? Flags = null) : ICharFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "pattern_replace",
			["pattern"] = Pattern,
			["replacement"] = Replacement
		};

		if (Flags != null)
			obj["flags"] = Flags;

		return obj;
	}
}

/// <summary>A mapping char filter definition.</summary>
/// <param name="Mappings">Inline replacement rules in the form <c>key =&gt; value</c>.</param>
/// <param name="MappingsPath">Path of a file with the rules, one per line, relative to the Elasticsearch config directory.</param>
internal sealed record MappingCharFilterDefinition(IReadOnlyList<string>? Mappings = null, string? MappingsPath = null) : ICharFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "mapping"
		};

		if (Mappings is { Count: > 0 })
			obj["mappings"] = new JsonArray(Mappings.Select(m => JsonValue.Create(m)).ToArray());

		if (MappingsPath != null)
			obj["mappings_path"] = MappingsPath;

		return obj;
	}
}

/// <summary>An html_strip char filter definition.</summary>
/// <param name="EscapedTags">Tag names (such as <c>b</c>) whose tags are kept in the text instead of being stripped.</param>
internal sealed record HtmlStripCharFilterDefinition(IReadOnlyList<string>? EscapedTags = null) : ICharFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "html_strip"
		};

		if (EscapedTags is { Count: > 0 })
			obj["escaped_tags"] = new JsonArray(EscapedTags.Select(t => JsonValue.Create(t)).ToArray());

		return obj;
	}
}

/// <summary>A kuromoji_iteration_mark char filter definition.</summary>
/// <param name="NormalizeKanji">Whether to expand kanji iteration marks to the repeated character.</param>
/// <param name="NormalizeKana">Whether to expand kana iteration marks to the repeated character.</param>
internal sealed record KuromojiIterationMarkCharFilterDefinition(bool NormalizeKanji = true, bool NormalizeKana = true) : ICharFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "kuromoji_iteration_mark"
		};

		if (!NormalizeKanji)
			obj["normalize_kanji"] = false;

		if (!NormalizeKana)
			obj["normalize_kana"] = false;

		return obj;
	}
}

/// <summary>An icu_normalizer char filter definition.</summary>
/// <param name="Name">The normalization form: <c>nfc</c>, <c>nfkc</c> or <c>nfkc_cf</c> (the default, which also case-folds).</param>
/// <param name="Mode"><c>compose</c> (the default) or <c>decompose</c>.</param>
internal sealed record IcuNormalizerCharFilterDefinition(string Name = "nfkc_cf", string? Mode = null) : ICharFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "icu_normalizer",
			["name"] = Name
		};

		if (Mode != null)
			obj["mode"] = Mode;

		return obj;
	}
}
