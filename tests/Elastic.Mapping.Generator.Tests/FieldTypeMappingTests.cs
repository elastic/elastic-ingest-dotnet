// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.RegularExpressions;

namespace Elastic.Mapping.Generator.Tests;

/// <summary>The field type the generator infers for a CLR type is one that holds what System.Text.Json writes for it.</summary>
public partial class FieldTypeMappingTests
{
	// CLR type, expected Elasticsearch type
	private static readonly (string Clr, string Expected)[] Inferred =
	[
		("string", "text"),
		("int", "integer"), ("long", "long"), ("short", "short"),
		// Elasticsearch byte is signed (-128..127): .NET byte (0..255) needs short, sbyte fits byte
		("byte", "short"), ("sbyte", "byte"),
		// unsigned types do not fit the signed type of the same width
		("ushort", "integer"), ("uint", "long"), ("ulong", "unsigned_long"),
		("float", "float"), ("double", "double"), ("decimal", "double"), ("System.Half", "half_float"),
		("bool", "boolean"),
		("System.DateTime", "date"), ("System.DateTimeOffset", "date"), ("System.DateOnly", "date"),
		("System.TimeSpan", "keyword"), ("System.TimeOnly", "keyword"),
		("System.Guid", "keyword"), ("char", "keyword"), ("System.Uri", "keyword"), ("System.Version", "keyword"),
		("System.Net.IPAddress", "ip"),
		// one base64 string, not an array of numbers
		("byte[]", "binary"), ("System.Memory<byte>", "binary"), ("System.ReadOnlyMemory<byte>", "binary"),
		// collections are the type of their elements
		("int[]", "integer"), ("System.Collections.Generic.List<ulong>", "unsigned_long"), ("System.Collections.Generic.List<byte>", "short"),
		// nullable is the type itself
		("int?", "integer"), ("System.DateOnly?", "date"), ("System.Half?", "half_float"), ("byte[]?", "binary"),
		// no fixed sub-fields
		("System.Collections.Generic.Dictionary<string, string>", "object"),
		("System.Collections.Generic.IDictionary<string, object>", "object"),
		("System.Collections.Generic.IReadOnlyDictionary<string, int>", "object"),
		("System.Text.Json.JsonElement", "object"),
		("object", "object")
	];

	[Test]
	public void Every_clr_type_is_mapped_to_a_type_that_holds_what_system_text_json_writes()
	{
		var properties = Inferred.Select((t, i) => $"\tpublic {t.Clr} P{i} {{ get; set; }} = default!;");
		var fields = GeneratedFields(string.Join("\n", properties));

		for (var i = 0; i < Inferred.Length; i++)
			fields["p" + i].Should().Be(Inferred[i].Expected, Inferred[i].Clr);
	}

	[Test]
	public void The_properties_of_framework_types_are_not_mapped_as_sub_fields()
	{
		var result = Compile("""
			public System.Collections.Generic.Dictionary<string, string> Labels { get; set; } = new();
			public System.Net.IPAddress Ip { get; set; } = System.Net.IPAddress.Any;
			public System.TimeSpan Span { get; set; }
			public System.Uri Link { get; set; } = null!;
			public System.Text.Json.Nodes.JsonNode? Node { get; set; }
			""");

		result.Source.Should().NotContain("\"properties\": { \"length\"");
		result.Source.Should().NotContain("addressFamily");
		result.Source.Should().NotContain("totalDays");
		result.Source.Should().NotContain("absoluteUri");
		result.Source.Should().NotContain("propertyNameCaseInsensitive");
	}

	[Test]
	public void The_properties_of_a_user_type_still_are_mapped_as_sub_fields()
	{
		var result = Compile("""
			public Address Home { get; set; } = new();
			public System.Collections.Generic.List<Address> Others { get; set; } = [];
			""", extraTypes: "public class Address { public string Street { get; set; } = \"\"; public int Number { get; set; } }");

		result.Source.Should().Contain("\"home\": { \"type\": \"object\", \"properties\": { \"street\": { \"type\": \"text\"");
		result.Source.Should().Contain("\"others\": { \"type\": \"object\", \"properties\": { \"street\"");
	}

	// attribute, expected type, expected extra json
	private static readonly (string Attribute, string Type, string Json)[] Attributes =
	[
		("[Integer]", "integer", ""),
		("[Integer(DocValues = false, Index = false)]", "integer", ", \"doc_values\": false, \"index\": false"),
		("[Short]", "short", ""),
		("[Byte]", "byte", ""),
		("[Float(Index = false)]", "float", ", \"index\": false"),
		("[HalfFloat]", "half_float", ""),
		("[UnsignedLong]", "unsigned_long", ""),
		("[ScaledFloat]", "scaled_float", ", \"scaling_factor\": 100"),
		("[ScaledFloat(ScalingFactor = 1000)]", "scaled_float", ", \"scaling_factor\": 1000"),
		("[ScaledFloat(ScalingFactor = 0.5)]", "scaled_float", ", \"scaling_factor\": 0.5"),
		("[DateNanos]", "date_nanos", ""),
		("[DateNanos(Format = \"strict_date_optional_time_nanos\")]", "date_nanos", ", \"format\": \"strict_date_optional_time_nanos\""),
		("[Binary]", "binary", ""),
		("[Binary(Store = true)]", "binary", ", \"store\": true")
	];

	[Test]
	public void Every_field_attribute_sets_its_type_and_options()
	{
		var properties = Attributes.Select((a, i) => $"\t{a.Attribute} public decimal P{i} {{ get; set; }}");
		var result = Compile(string.Join("\n", properties));

		for (var i = 0; i < Attributes.Length; i++)
			result.Source.Should().Contain($"\"p{i}\": {{ \"type\": \"{Attributes[i].Type}\"{Attributes[i].Json} }}", Attributes[i].Attribute);
	}

	[Test]
	public void The_scaling_factor_is_written_the_same_in_every_culture()
	{
		var previous = System.Globalization.CultureInfo.CurrentCulture;
		try
		{
			System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
			var result = Compile("[ScaledFloat(ScalingFactor = 0.5)] public decimal Price { get; set; }");
			result.Source.Should().Contain("\"scaling_factor\": 0.5");
		}
		finally
		{
			System.Globalization.CultureInfo.CurrentCulture = previous;
		}
	}

	private static Dictionary<string, string> GeneratedFields(string properties)
	{
		var source = Compile(properties).Source;
		return TypePattern().Matches(source).GroupBy(m => m.Groups[1].Value).ToDictionary(g => g.Key, g => g.First().Groups[2].Value);
	}


	private static CompiledMapping Compile(string properties, string extraTypes = "")
	{
		var source = Sources.Usings + "namespace Demo;\n\n"
			+ "public class Doc\n{\n\t[Id] [Keyword] public string Identity { get; set; } = \"\";\n" + properties + "\n}\n"
			+ extraTypes + "\n\n"
			+ "[ElasticsearchMappingContext]\n[Index<Doc>(Name = \"docs\")]\npublic static partial class DocContext;\n";

		var result = GeneratorHarness.Run(source);
		result.CompilationErrors.Should().BeEmpty(string.Join("\n", result.CompilationErrors.Take(5)));
		return new CompiledMapping(result.Source("DocContext.g.cs"));
	}

	private sealed record CompiledMapping(string Source);

	[GeneratedRegex("\"([a-zA-Z0-9]+)\": \\{ \"type\": \"([a-z_]+)\"")]
	private static partial Regex TypePattern();
}
