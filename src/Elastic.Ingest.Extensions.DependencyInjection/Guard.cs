// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Ingest.Extensions.DependencyInjection;

internal static class Guard
{
	// netstandard2.0 has no ArgumentNullException.ThrowIfNull
	public static T NotNull<T>(T? value, string name) where T : class => value ?? throw new ArgumentNullException(name);
}
