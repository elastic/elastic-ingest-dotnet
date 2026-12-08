// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;

namespace Elastic.Mapping.Tests;

/// <summary>Without a context the resolver names a field the way System.Text.Json writes the property.</summary>
public class CamelCaseParityTests
{
	[Test]
	public void The_reflection_fallback_names_every_short_identifier_like_system_text_json()
	{
		// every identifier up to six characters over capitals, lower case letters and a digit: acronyms, digits and word breaks in each position
		var names = new List<string>();
		var layer = new List<string> { "" };
		for (var length = 1; length <= 6; length++)
		{
			layer = [.. layer.SelectMany(prefix => "ABab1".Select(c => prefix + c))];
			names.AddRange(layer.Where(n => !char.IsDigit(n[0])));
		}

		var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("CamelCaseParity"), AssemblyBuilderAccess.Run).DefineDynamicModule("m");
		var builder = module.DefineType("Doc", TypeAttributes.Public);
		foreach (var name in names)
		{
			var field = builder.DefineField("_" + name, typeof(string), FieldAttributes.Private);
			var property = builder.DefineProperty(name, PropertyAttributes.None, typeof(string), null);
			var getter = builder.DefineMethod("get_" + name, MethodAttributes.Public | MethodAttributes.SpecialName, typeof(string), Type.EmptyTypes);
			var il = getter.GetILGenerator();
			il.Emit(OpCodes.Ldarg_0);
			il.Emit(OpCodes.Ldfld, field);
			il.Emit(OpCodes.Ret);
			property.SetGetMethod(getter);
		}

		var type = builder.CreateType();
		var resolver = new TypeFieldMetadataResolver();
		var mismatches = type.GetProperties()
			.Select(p => (p.Name, Actual: resolver.Resolve(p), Expected: JsonNamingPolicy.CamelCase.ConvertName(p.Name)))
			.Where(x => x.Actual != x.Expected)
			.Take(5)
			.ToList();

		type.GetProperties().Length.Should().Be(names.Count);
		mismatches.Should().BeEmpty();
	}
}
