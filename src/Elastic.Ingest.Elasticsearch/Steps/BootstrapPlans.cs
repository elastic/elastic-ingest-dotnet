// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>The bootstrap plans of the usual targets.</summary>
public static class BootstrapPlans
{
	private static StepPlan Plan(params IIngestStep[] steps) => StepPlan.Create(BootstrapKeys.Available, steps);

	/// <summary>A plan that does nothing, for a target whose templates Elasticsearch manages.</summary>
	public static StepPlan None() => Plan();

	/// <summary>Component templates, then the data stream template.</summary>
	public static StepPlan DataStream() => Plan(new ComponentTemplateStep(), new DataStreamTemplateStep());

	/// <summary>Component templates, then the data stream template with a data retention for the data stream lifecycle.</summary>
	public static StepPlan DataStream(string retention) => Plan(new ComponentTemplateStep(), new DataStreamTemplateStep(retention));

	/// <summary>An ILM policy, then component templates that use it, then the data stream template.</summary>
	public static StepPlan DataStreamWithIlm(string ilmPolicyName, string? hotMaxAge = null, string? deleteMinAge = null) =>
		Plan(new IlmPolicyStep(ilmPolicyName, hotMaxAge, deleteMinAge), new ComponentTemplateStep(ilmPolicyName), new DataStreamTemplateStep());

	/// <summary>Component templates, then the index template, then, by default, a patch of the mapping of an existing index.</summary>
	public static StepPlan Index(bool patchExistingMappings = true) =>
		patchExistingMappings
			? Plan(new ComponentTemplateStep(), new IndexTemplateStep(), new IndexMappingPatchStep())
			: Plan(new ComponentTemplateStep(), new IndexTemplateStep());

	/// <summary>An ILM policy, then component templates that use it, then the index template, then, by default, a patch of the mapping of an existing index.</summary>
	public static StepPlan IndexWithIlm(string ilmPolicyName, string? hotMaxAge = null, string? deleteMinAge = null, bool patchExistingMappings = true) =>
		patchExistingMappings
			? Plan(
				new IlmPolicyStep(ilmPolicyName, hotMaxAge, deleteMinAge),
				new ComponentTemplateStep(ilmPolicyName),
				new IndexTemplateStep(),
				new IndexMappingPatchStep()
			)
			: Plan(new IlmPolicyStep(ilmPolicyName, hotMaxAge, deleteMinAge), new ComponentTemplateStep(ilmPolicyName), new IndexTemplateStep());
}
