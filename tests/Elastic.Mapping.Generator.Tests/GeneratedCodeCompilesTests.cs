// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text;
using CsCheck;

namespace Elastic.Mapping.Generator.Tests;

/// <summary>
/// For random valid shapes (namespace, nesting, accessibility, property types, attributes, registrations)
/// the generator reports nothing and what it generates compiles.
/// </summary>
public class GeneratedCodeCompilesTests
{
	private static readonly string[] ClrTypes =
	[
		"string", "string?", "int", "int?", "long", "short", "byte", "sbyte", "uint", "ulong", "ushort", "float", "double", "decimal", "bool", "bool?", "char",
		"System.Half", "System.DateTime", "System.DateTimeOffset", "System.DateTimeOffset?", "System.DateOnly", "System.TimeOnly", "System.TimeSpan", "System.Guid",
		"System.Uri", "System.Version", "System.Net.IPAddress", "byte[]", "int[]", "string[]", "System.Collections.Generic.List<string>",
		"System.Collections.Generic.List<int>", "System.Collections.Generic.Dictionary<string, string>", "System.Collections.Generic.IDictionary<string, object>",
		"System.Text.Json.JsonElement", "object", "Color", "Color?", "Address", "Address?", "System.Collections.Generic.List<Address>", "Address[]"
	];

	// attributes that go with any type: they only name the Elasticsearch type
	private static readonly string[] Attributes =
	[
		"", "", "", "[Keyword]", "[Text]", "[Long]", "[Double]", "[Date]", "[Boolean]", "[Ip]", "[Flattened]", "[Object]", "[Nested]", "[JsonIgnore]", "[JsonPropertyName(\"custom_name\")]"
	];

	private static readonly string[] DateTypes = ["System.DateTime", "System.DateTime?", "System.DateTimeOffset", "System.DateTimeOffset?"];
	private static readonly string[] IdTypes = ["string", "string?", "int", "long", "System.Guid", "int?"];
	private static readonly string[] Namespaces = ["", "Demo", "Acme.Search.Docs"];
	private static readonly string[] Kinds = ["class", "struct", "record", "record struct"];

	private sealed record Shape(
		string Namespace,
		string[] Containers,
		bool PublicDocument,
		bool PublicContext,
		(string Type, string Attribute)[] Properties,
		string? IdType,
		string? TimestampType,
		string? BatchType,
		string? UpdatedType,
		int Registrations,
		bool DataStream,
		string[] ContainerKinds
	);

	private static readonly Gen<string?> OptionalDate = Gen.Select(Gen.Bool, Gen.OneOf(DateTypes)).Select(t => t.Item1 ? t.Item2 : null);

	private static readonly Gen<Shape> Shapes =
		Gen.Select(
			Gen.Select(
				Gen.OneOf(Namespaces),
				Gen.Int[0, 2],
				Gen.Bool,
				Gen.Bool,
				Gen.Select(Gen.OneOf(ClrTypes), Gen.OneOf(Attributes)).List[1, 10],
				Gen.Int[1, 3],
				Gen.Bool,
				Gen.OneOf(Kinds).List[2, 2]
			),
			Gen.Select(Gen.Select(Gen.Bool, Gen.OneOf(IdTypes)).Select(t => t.Item1 ? t.Item2 : null), OptionalDate, OptionalDate, OptionalDate),
			(a, b) => new Shape(
				a.Item1,
				[.. Enumerable.Range(0, a.Item2).Select(i => "Holder" + i)],
				a.Item3,
				a.Item4,
				[.. a.Item5.Select(p => (p.Item1, p.Item2))],
				b.Item1,
				b.Item2,
				b.Item3,
				b.Item4,
				a.Item6,
				a.Item7,
				[.. a.Item8]
			)
		);

	private static string Render(Shape shape)
	{
		// a [JsonIgnore] on the same property twice or a duplicate attribute argument would be a mistake of the test, not the generator
		var sb = new StringBuilder(Sources.Usings);
		if (shape.Namespace.Length > 0)
			sb.Append("namespace ").Append(shape.Namespace).Append(";\n");

		sb.Append("public enum Color { Red, Green }\n");
		sb.Append("public class Address { public string Street { get; set; } = \"\"; public int Number { get; set; } public System.DateTime Since { get; set; } }\n");

		var documentAccess = shape.PublicDocument ? "public" : "internal";
		sb.Append(documentAccess).Append(" class Doc\n{\n");
		if (shape.IdType != null)
			sb.Append("\t[Id] public ").Append(shape.IdType).Append(" Key { get; set; }\n");
		if (shape.TimestampType != null)
			sb.Append("\t[Timestamp] public ").Append(shape.TimestampType).Append(" At { get; set; }\n");
		if (shape.BatchType != null)
			sb.Append("\t[BatchIndexDate] public ").Append(shape.BatchType).Append(" Batch { get; set; }\n");
		if (shape.UpdatedType != null)
			sb.Append("\t[LastUpdated] public ").Append(shape.UpdatedType).Append(" Updated { get; set; }\n");
		for (var i = 0; i < shape.Properties.Length; i++)
		{
			var (type, attribute) = shape.Properties[i];
			sb.Append('\t').Append(attribute).Append(" public ").Append(type).Append(" P").Append(i).Append(" { get; set; } = default!;\n");
		}

		sb.Append("}\n");

		// the containers are partial types the context sits in: a type kind that can hold a nested static class
		for (var i = 0; i < shape.Containers.Length; i++)
			sb.Append(documentAccess == "public" || true ? "public " : "").Append("partial ").Append(shape.ContainerKinds[i]).Append(' ').Append(shape.Containers[i]).Append("\n{\n");

		sb.Append("[ElasticsearchMappingContext]\n");
		for (var r = 0; r < shape.Registrations; r++)
		{
			var variant = shape.Registrations > 1 ? ", Variant = \"V" + r + "\"" : "";
			if (shape.DataStream)
				sb.Append("[DataStream<Doc>(Type = \"logs\", Dataset = \"app").Append(r).Append('"').Append(variant).Append(")]\n");
			else
				sb.Append("[Index<Doc>(Name = \"docs").Append(r).Append('"').Append(variant).Append(")]\n");
		}

		sb.Append(shape.PublicContext && shape.PublicDocument ? "public" : "internal").Append(" static partial class Ctx { }\n");
		for (var i = 0; i < shape.Containers.Length; i++)
			sb.Append("}\n");

		return sb.ToString();
	}

	[Test]
	public void Generated_code_of_random_valid_shapes_compiles()
	{
		Shapes.Sample(
			shape =>
			{
				var source = Render(shape);
				var result = GeneratorHarness.Run(source);
				var problems = result.GeneratorDiagnostics.Select(d => d.Id + " " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
					.Concat(result.CompilationErrors.Take(5).Select(e => e.ToString()))
					.ToList();
				if (problems.Count > 0)
					throw new InvalidOperationException(string.Join("\n", problems) + "\n--- source ---\n" + source);
			},
			iter: 120
		);
	}
}
