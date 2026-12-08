// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Mapping.Tests;

[NotInParallel]
public class ResolveEdgeCaseTests
{
	private static readonly string[] EnvironmentVariables = ["DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT", "ENVIRONMENT"];

	private static ElasticsearchTypeContext NoStrategyNoType() =>
		TestMappingContext.SimpleDocument.Context with { IndexStrategy = null, MappedType = null };

	[Test]
	public void ResolveSearchPattern_WithoutStrategyAndType_Throws()
	{
		var act = () => NoStrategyNoType().ResolveSearchPattern();
		InvalidOperationException? ex = null;
		try { _ = act(); }
		catch (InvalidOperationException e) { ex = e; }

		ex.Should().NotBeNull("it used to return the meaningless \"-*\"");
	}

	[Test]
	public void ResolveTemplateName_WithoutStrategyAndType_Throws()
	{
		var act = () => NoStrategyNoType().ResolveTemplateName();
		InvalidOperationException? ex = null;
		try { _ = act(); }
		catch (InvalidOperationException e) { ex = e; }

		ex.Should().NotBeNull("it used to return the meaningless \"-template\"");
	}

	[Test]
	public void ResolveDefaultNamespace_SkipsEmptyAndWhitespaceVariables()
	{
		var saved = EnvironmentVariables.ToDictionary(n => n, Environment.GetEnvironmentVariable);
		try
		{
			Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "");
			Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "  ");
			Environment.SetEnvironmentVariable("ENVIRONMENT", "staging");
			ElasticsearchTypeContext.ResolveDefaultNamespace().Should().Be("staging");

			Environment.SetEnvironmentVariable("ENVIRONMENT", "");
			ElasticsearchTypeContext.ResolveDefaultNamespace().Should().Be(ElasticsearchTypeContext.DefaultNamespaceFallback);
		}
		finally
		{
			foreach (var (name, value) in saved)
				Environment.SetEnvironmentVariable(name, value);
		}
	}
}
