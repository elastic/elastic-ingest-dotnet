// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Mapping;

/// <summary>Well-known values for the <c>MappingVersion</c> of <c>[Index&lt;T&gt;]</c> and <c>[DataStream&lt;T&gt;]</c>.</summary>
public static class MappingVersions
{
	/// <summary>
	/// Takes the version of the assembly that contains the mapping context, read at runtime from
	/// <c>typeof(Context).Assembly.GetName().Version</c>, so the mapping version follows the project's <c>&lt;Version&gt;</c>.
	/// <example>
	/// <code>[Index&lt;Product&gt;(Name = "products", MappingVersion = MappingVersions.FromAssembly)]</code>
	/// </example>
	/// </summary>
	public const string FromAssembly = "{assembly}";
}
