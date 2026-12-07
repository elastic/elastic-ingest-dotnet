// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.IO;
using System.Text;

namespace Elastic.Ingest.Elasticsearch.Tests;

/// <summary>
/// Keeps a diagram in the documentation equal to the specification it describes. The page holds the generated Mermaid between
/// <c>&lt;!-- spec:name --&gt;</c> markers; a test compares it with what the spec produces now. Run the tests with
/// <c>SNAPSHOT_ACCEPT=1</c> to rewrite the page, then read the diff.
/// </summary>
internal static class SpecDoc
{
	// the tests of the specs run in parallel and each one rewrites its own block of the same page
	private static readonly object Gate = new();

	public static void Verify(string page, string name, string mermaid)
	{
		lock (Gate)
			VerifyLocked(page, name, mermaid);
	}

	private static void VerifyLocked(string page, string name, string mermaid)
	{
		var path = Path.Combine(FindRoot(), page.Replace('/', Path.DirectorySeparatorChar));
		var text = File.ReadAllText(path).Replace("\r\n", "\n");
		var open = $"<!-- spec:{name} -->\n";
		var close = $"<!-- /spec:{name} -->";
		var start = text.IndexOf(open, StringComparison.Ordinal);
		var end = text.IndexOf(close, StringComparison.Ordinal);
		if (start < 0 || end < start)
			throw new InvalidOperationException($"{page} has no '{open.Trim()}' ... '{close}' block for the spec '{name}'.");

		var block = new StringBuilder().Append("```mermaid\n").Append(mermaid.Replace("\r\n", "\n").TrimEnd()).Append("\n```\n").ToString();
		var current = text.AsSpan(start + open.Length, end - start - open.Length).ToString();
		if (current == block)
			return;

		if (Environment.GetEnvironmentVariable("SNAPSHOT_ACCEPT") == "1")
		{
			File.WriteAllText(path, string.Concat(text.AsSpan(0, start + open.Length), block, text.AsSpan(end)));
			return;
		}
		throw new InvalidOperationException(
			$"The diagram of the spec '{name}' in {page} is not what the spec produces. Run the tests with SNAPSHOT_ACCEPT=1 to rewrite it.\n--- generated ---\n{block}"
		);
	}

	private static string FindRoot()
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir != null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
			dir = dir.Parent;
		return dir?.FullName ?? throw new InvalidOperationException("global.json was not found above " + AppContext.BaseDirectory);
	}
}
