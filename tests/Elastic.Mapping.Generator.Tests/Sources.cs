// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Mapping.Generator.Tests;

/// <summary>Small inputs for the generator tests.</summary>
internal static class Sources
{
	public const string Usings = "using Elastic.Mapping;\nusing Elastic.Mapping.Mappings;\nusing System.Text.Json.Serialization;\n";

	public const string Basic = Usings + """
		namespace Demo;

		public class Article
		{
			[Id] [Keyword] public string Id { get; set; } = "";
			[Text] public string Title { get; set; } = "";
			[Date] public System.DateTimeOffset Created { get; set; }
		}

		[ElasticsearchMappingContext]
		[Index<Article>(Name = "articles")]
		public static partial class DemoContext;
		""";

	public const string Second = Usings + """
		namespace Demo;

		public class Product
		{
			[Id] [Keyword] public string Sku { get; set; } = "";
			[Text] public string Name { get; set; } = "";
		}

		[ElasticsearchMappingContext]
		[Index<Product>(Name = "products")]
		public static partial class ShopContext;
		""";

	/// <summary>Object-typed parent <c>meta</c> with AddField on a child: EMAP001. Leaf parent <c>name</c> with AddProperty: EMAP002.</summary>
	public const string Misuse = Usings + """
		namespace Demo;

		public class Meta { [Keyword] public string Tag { get; set; } = ""; }

		public class Doc
		{
			[Id] [Keyword] public string Id { get; set; } = "";
			[Object] public Meta Meta { get; set; } = new();
			[Keyword] public string Name { get; set; } = "";
		}

		[ElasticsearchMappingContext]
		[Index<Doc>(Name = "docs")]
		public static partial class MisuseContext
		{
			public static MappingsBuilder<Doc> ConfigureDocMappings(MappingsBuilder<Doc> m) => m
				.AddField("meta.extra", f => f.Keyword())
				.AddProperty("name.sub", p => p.Keyword());
		}
		""";

	public const string Valid = Usings + """
		namespace Demo;

		public class Meta { [Keyword] public string Tag { get; set; } = ""; }

		public class Doc
		{
			[Id] [Keyword] public string Id { get; set; } = "";
			[Object] public Meta Meta { get; set; } = new();
			[Keyword] public string Name { get; set; } = "";
		}

		[ElasticsearchMappingContext]
		[Index<Doc>(Name = "docs")]
		public static partial class ValidContext
		{
			public static MappingsBuilder<Doc> ConfigureDocMappings(MappingsBuilder<Doc> m) => m
				.AddProperty("meta.extra", p => p.Keyword())
				.AddField("name.sub", f => f.Keyword());
		}
		""";

	/// <summary>Same entity enriched from two contexts: ELASTIC001.</summary>
	public const string DuplicateAi = Usings + """
		namespace Demo;

		public class Page
		{
			[Id] [Keyword] public string Url { get; set; } = "";
			[AiInput] [Text] public string Body { get; set; } = "";
			[AiField("A summary.")] [Text] public string? Summary { get; set; }
		}

		[ElasticsearchMappingContext]
		[Index<Page>(Name = "pages-a")]
		[AiEnrichment<Page>(Role = "r", MatchField = "url")]
		public static partial class ContextA;

		[ElasticsearchMappingContext]
		[Index<Page>(Name = "pages-b")]
		[AiEnrichment<Page>(Role = "r", MatchField = "url")]
		public static partial class ContextB;
		""";

	/// <summary>A nested type that two documents of two contexts share. <see cref="SharedMetaAlpha"/> sorts first and hosts the nested builder.</summary>
	public const string SharedMetaTypes = Usings + """
		namespace Demo;

		public class Meta { [Keyword] public string Key { get; set; } = ""; [Text] public string Value { get; set; } = ""; }
		""";

	public const string SharedMetaAlpha = Usings + """
		namespace Demo;

		public class AlphaDoc { [Id] [Keyword] public string Id { get; set; } = ""; [Object] public Meta Meta { get; set; } = new(); }

		[ElasticsearchMappingContext]
		[Index<AlphaDoc>(Name = "alpha")]
		public static partial class AlphaContext;
		""";

	public const string SharedMetaBeta = Usings + """
		namespace Demo;

		public class BetaDoc { [Id] [Keyword] public string Id { get; set; } = ""; [Object] public Meta Meta { get; set; } = new(); }

		[ElasticsearchMappingContext]
		[Index<BetaDoc>(Name = "beta")]
		public static partial class BetaContext;
		""";
}
