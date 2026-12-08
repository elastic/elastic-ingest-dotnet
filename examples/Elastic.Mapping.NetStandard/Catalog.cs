// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Generic;
using Elastic.Mapping;
using Elastic.Mapping.Analysis;
using Elastic.Mapping.Mappings;

namespace Elastic.Mapping.NetStandard;

[ElasticsearchMappingContext]
[Index<Product>(Name = "products", Configuration = typeof(ProductConfiguration))]
public static partial class CatalogContext { }

public class Product
{
	[Keyword]
	public string Sku { get; set; } = string.Empty;

	[Text]
	public string Name { get; set; } = string.Empty;
}

/// <summary>IConfigureElasticsearch is available on netstandard2.0 too.</summary>
public class ProductConfiguration : IConfigureElasticsearch<Product>
{
	public AnalysisBuilder ConfigureAnalysis(AnalysisBuilder analysis) => analysis;

	public MappingsBuilder<Product> ConfigureMappings(MappingsBuilder<Product> mappings) => mappings;

	public IReadOnlyDictionary<string, string>? IndexSettings => new Dictionary<string, string> { ["index.default_pipeline"] = "products" };
}

public static class Check
{
	/// <summary>The generated context reads the configuration: the setting reaches the type context.</summary>
	public static bool SettingReachesTheContext() => CatalogContext.Product.Context.IndexSettings?["index.default_pipeline"] == "products";
}
