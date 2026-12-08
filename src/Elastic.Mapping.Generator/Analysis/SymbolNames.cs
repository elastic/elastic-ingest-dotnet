// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Microsoft.CodeAnalysis;

namespace Elastic.Mapping.Generator.Analysis;

internal static class SymbolNames
{
	/// <summary>The namespace of a symbol, empty for the global namespace (Roslyn displays that one as <c>&lt;global namespace&gt;</c>).</summary>
	public static string NamespaceName(this ISymbol symbol) =>
		symbol.ContainingNamespace is null or { IsGlobalNamespace: true } ? string.Empty : symbol.ContainingNamespace.ToDisplayString();

	/// <summary>True when the type and every type that contains it is public, so code outside the assembly can name it.</summary>
	public static bool IsEffectivelyPublic(this INamedTypeSymbol type)
	{
		for (ITypeSymbol? current = type; current != null; current = current.ContainingType)
		{
			if (current.DeclaredAccessibility != Accessibility.Public)
				return false;
		}

		// a type argument that is not public (Doc<Hidden>) hides the type just the same
		return type.TypeArguments.All(a => a is not INamedTypeSymbol named || named.IsEffectivelyPublic());
	}
}
