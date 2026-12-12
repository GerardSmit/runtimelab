// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Net.Http;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

[assembly: SupportedOSPlatform("browser")]

namespace WorkerApp;

// A serverless request handler of the kind a Cloudflare Worker runs: a hello world route plus a route that
// fetches another resource and returns a JSON summary of it. "worker.mjs" is the JS side.
internal static partial class Program
{
    private static readonly HttpClient s_client = new();

    private static int Main() => 0;

    [JSExport]
    internal static async Task<string> HandleAsync(string url)
    {
        Uri uri = new(url);
        if (uri.AbsolutePath == "/")
        {
            return "Hello from .NET";
        }

        // "/fetch?url=..." returns the status and length of another resource.
        string target = Uri.UnescapeDataString(uri.Query.TrimStart('?').Replace("url=", ""));
        using HttpResponseMessage response = await s_client.GetAsync(target);
        string body = await response.Content.ReadAsStringAsync();
        Summary summary = new((int)response.StatusCode, body.Length, DateTimeOffset.UtcNow.ToString("O"));
        return JsonSerializer.Serialize(summary, WorkerJsonContext.Default.Summary);
    }
}

internal sealed record Summary(int Status, int Length, string Time);

[JsonSerializable(typeof(Summary))]
internal sealed partial class WorkerJsonContext : JsonSerializerContext;
