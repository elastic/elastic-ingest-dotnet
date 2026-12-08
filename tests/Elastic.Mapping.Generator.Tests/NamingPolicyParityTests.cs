// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CsCheck;

namespace Elastic.Mapping.Generator.Tests;

/// <summary>The field name the generator derives from a property must be the name System.Text.Json writes for it.</summary>
public partial class NamingPolicyParityTests
{
	private static readonly string[] Handpicked =
	[
		"Id", "ID", "Url", "URL", "HTTPStatus", "XMLHttpRequest", "IPAddress", "IOError", "A", "AB", "ABC", "AbC",
		"Name2", "Name2Id", "User_Id", "_Private", "OAuth", "OAuth2Token", "HTMLParser", "CPUs", "MyURLs", "X", "XY", "XYz"
	];

	// letters of both cases and digits and an underscore: acronyms, digits and word breaks in every position
	private static readonly Gen<string> Identifier =
		Gen.Char["ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"]
			.SelectMany(first => Gen.Char["ABCDXYZabcdxyz019_"].List[0, 9].Select(rest => first + new string([.. rest])));

	private static readonly (string Name, string? Option, Func<string, string> Expected)[] Policies =
	[
		("camelCase (the default)", null, JsonNamingPolicy.CamelCase.ConvertName),
		("camelCase", "JsonKnownNamingPolicy.CamelCase", JsonNamingPolicy.CamelCase.ConvertName),
		("snake_case_lower", "JsonKnownNamingPolicy.SnakeCaseLower", JsonNamingPolicy.SnakeCaseLower.ConvertName),
		("SNAKE_CASE_UPPER", "JsonKnownNamingPolicy.SnakeCaseUpper", JsonNamingPolicy.SnakeCaseUpper.ConvertName),
		("kebab-case-lower", "JsonKnownNamingPolicy.KebabCaseLower", JsonNamingPolicy.KebabCaseLower.ConvertName),
		("KEBAB-CASE-UPPER", "JsonKnownNamingPolicy.KebabCaseUpper", JsonNamingPolicy.KebabCaseUpper.ConvertName)
	];

	[Test]
	public void Handpicked_names_match_system_text_json()
	{
		foreach (var policy in Policies)
			AssertParity(Handpicked, policy.Option, policy.Expected, policy.Name);
	}

	[Test]
	public void Generated_names_match_system_text_json()
	{
		Identifier.List[150].Sample(names =>
		{
			var distinct = names.Distinct().ToArray();
			foreach (var policy in Policies)
				AssertParity(distinct, policy.Option, policy.Expected, policy.Name);
		}, iter: 4);
	}

	private static void AssertParity(string[] names, string? option, Func<string, string> expected, string policyName)
	{
		var properties = string.Join("\n", names.Select(n => "\t[Keyword] public string " + n + " { get; set; } = \"\";"));
		var jsonContext = option is null
			? ""
			: "[JsonSourceGenerationOptions(PropertyNamingPolicy = " + option + ")]\n"
				+ "public abstract partial class DocJson : JsonSerializerContext { protected DocJson() : base(null) { } }\n";
		var contextAttribute = option is null ? "[ElasticsearchMappingContext]" : "[ElasticsearchMappingContext(JsonContext = typeof(DocJson))]";
		var source = Sources.Usings + "namespace Demo;\n\n"
			+ "public class Doc\n{\n\t[Id] [Keyword] public string Identity { get; set; } = \"\";\n" + properties + "\n}\n\n"
			+ jsonContext + "\n"
			+ contextAttribute + "\n[Index<Doc>(Name = \"docs\")]\npublic static partial class DocContext;\n";

		var result = GeneratorHarness.Run(source);
		result.CompilationErrors.Should().BeEmpty(string.Join("\n", result.CompilationErrors.Take(5)));

		var generated = result.Source("DocContext.g.cs");
		var map = PropertyToField(generated);
		foreach (var name in names)
			map[name].Should().Be(expected(name), $"{policyName}: property {name}");
	}

	private static Dictionary<string, string> PropertyToField(string generated)
	{
		var start = generated.IndexOf("PropertyToField", StringComparison.Ordinal);
		var end = generated.IndexOf("FieldToProperty", start, StringComparison.Ordinal);
		return EntryPattern().Matches(generated[start..end]).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
	}

	[GeneratedRegex("\\[\"([^\"]+)\"\\] = \"([^\"]*)\"")]
	private static partial Regex EntryPattern();
}
