// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Elastic.Ingest.Elasticsearch.HttpBenchmarks;

/// <summary>
/// A loopback server that answers <c>_bulk</c> like a healthy Elasticsearch would, in a process of its own so that the CPU of the
/// client under test is not shared with it. It reads and, when asked, decompresses every body and counts the operations.
/// </summary>
internal static class BulkServer
{
	public static async Task RunAsync(int port, string scenario, int delayMs, bool fullItems = false)
	{
		var builder = WebApplication.CreateSlimBuilder();
		builder.Logging.ClearProviders();
		builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
		var app = builder.Build();

		long operations = 0, requests = 0, failedRequests = 0, failedItems = 0, bytes = 0;
		var random = new Random(42);
		var gate = new object();

		app.Map("/{**path}", async (HttpContext ctx) =>
		{
			var path = ctx.Request.Path.Value ?? "";
			if (path == "/_stats")
				return Results.Text($"{{\"requests\":{Volatile.Read(ref requests)},\"operations\":{Volatile.Read(ref operations)},\"failed_requests\":{Volatile.Read(ref failedRequests)},\"failed_items\":{Volatile.Read(ref failedItems)},\"bytes\":{Volatile.Read(ref bytes)}}}", "application/json");

			if (!path.EndsWith("_bulk", StringComparison.Ordinal))
				return Results.Text("{}", "application/json");

			Stream body = ctx.Request.Body;
			if (string.Equals(ctx.Request.Headers.ContentEncoding, "gzip", StringComparison.OrdinalIgnoreCase))
				body = new GZipStream(body, CompressionMode.Decompress);

			var lines = 0;
			var buffer = new byte[64 * 1024];
			int read;
			long size = 0;
			while ((read = await body.ReadAsync(buffer).ConfigureAwait(false)) > 0)
			{
				size += read;
				for (var i = 0; i < read; i++)
					if (buffer[i] == (byte)'\n') lines++;
			}

			// every document is an action line and a source line
			var docs = lines / 2;
			_ = Interlocked.Increment(ref requests);
			_ = Interlocked.Add(ref bytes, size);

			if (delayMs > 0)
				await Task.Delay(delayMs).ConfigureAwait(false);

			double roll;
			lock (gate) roll = random.NextDouble();

			if (scenario == "flaky" && roll < 0.05)
			{
				_ = Interlocked.Increment(ref failedRequests);
				return Results.StatusCode(503);
			}

			_ = Interlocked.Add(ref operations, docs);
			// what a client that reads every item (BulkSender) needs: Elasticsearch answers with a status per item, the channel does not need it
			if (scenario != "partial" && !fullItems)
				return Results.Text("{\"errors\":false}", "application/json");

			// 2% of the items are rejected with 429, the channel retries them
			var sb = new StringBuilder("{\"errors\":true,\"items\":[");
			for (var i = 0; i < docs; i++)
			{
				double r;
				lock (gate) r = random.NextDouble();
				var status = scenario == "partial" && r < 0.02 ? 429 : 201;
				if (status == 429) _ = Interlocked.Increment(ref failedItems);
				if (i > 0) _ = sb.Append(',');
				_ = sb.Append("{\"index\":{\"status\":").Append(status).Append('}');
				if (status == 429) _ = sb.Append(",\"error\":{\"type\":\"es_rejected_execution_exception\",\"reason\":\"rejected\"}");
				_ = sb.Append('}');
			}

			_ = sb.Append("]}");
			return Results.Text(sb.ToString(), "application/json");
		});

		Console.WriteLine("READY");
		await app.RunAsync().ConfigureAwait(false);
	}
}
