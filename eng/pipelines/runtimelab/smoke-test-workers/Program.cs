// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

[assembly: SupportedOSPlatform("browser")]

namespace WorkersSmokeTest;

// A request handler on Cloudflare Workers: a hello route, a route that awaits timers, and a route that fetches another resource with HttpClient
// (which uses the Workers' fetch) and returns a JSON summary of it. "workers-entry.mjs" is the JS side.
internal static partial class Program
{
    private static readonly HttpClient s_client = new();

    private static int Main() => 0;

    [JSExport]
    internal static async Task<string> HandleAsync(string url)
    {
        Uri uri = new(url);
        if (uri.AbsolutePath == "/delay")
        {
            // Awaits timers of different lengths in a row, each of which a concurrent request may have replaced.
            int ms = int.Parse(uri.Query.TrimStart('?').Replace("ms=", ""), CultureInfo.InvariantCulture);
            await Task.Delay(ms);
            await Task.Delay(1);
            await Task.Delay(ms * 2);
            return "Delayed";
        }

        if (uri.AbsolutePath != "/fetch")
        {
            // Workers applications default to invariant globalization.
            return CultureInfo.CurrentCulture.Name == "" ? "Hello from .NET" : $"Unexpected culture '{CultureInfo.CurrentCulture.Name}'";
        }

        string target = Uri.UnescapeDataString(uri.Query.TrimStart('?').Replace("url=", ""));
        using HttpResponseMessage response = await s_client.GetAsync(target);
        string body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Serialize(new Summary((int)response.StatusCode, body.Length), SummaryContext.Default.Summary);
    }
}

internal sealed record Summary(int Status, int Length);

[JsonSerializable(typeof(Summary))]
internal sealed partial class SummaryContext : JsonSerializerContext;
