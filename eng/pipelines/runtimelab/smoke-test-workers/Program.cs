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

// A request handler on Cloudflare Workers: a hello route, a route that formats values for other cultures, a route that awaits timers, routes that start a timer and wait for it in a later request, and a route that fetches another resource with HttpClient
// (which uses the Workers' fetch) and returns a JSON summary of it. "workers-entry.mjs" is the JS side.
internal static partial class Program
{
    private static readonly HttpClient s_client = new();
    private static long s_timerFiredAt;

    private static int Main()
    {
        // Seeds that need not be cryptographically secure, which the global scope of a Worker must still give.
        _ = new Random().Next();
        _ = "seed".GetHashCode();
        return 0;
    }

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

        if (uri.AbsolutePath == "/bg")
        {
            // A timer that the request does not wait for: it is due after the request has ended.
            int ms = int.Parse(uri.Query.TrimStart('?').Replace("ms=", ""), CultureInfo.InvariantCulture);
            s_timerFiredAt = 0;
            _ = Task.Delay(ms).ContinueWith(_ => s_timerFiredAt = Environment.TickCount64);
            return "Started";
        }

        if (uri.AbsolutePath == "/hold")
        {
            // Waits inside the request; the result is when the timer of "/bg" ran, relative to the start of this request.
            int ms = int.Parse(uri.Query.TrimStart('?').Replace("ms=", ""), CultureInfo.InvariantCulture);
            long start = Environment.TickCount64;
            await Task.Delay(ms);
            long firedAt = s_timerFiredAt;
            return firedAt == 0 ? "fired=null" : $"fired={firedAt - start}";
        }

        if (uri.AbsolutePath == "/culture")
        {
            // Workers applications default to invariant globalization, where other cultures are not found. With culture
            // data (InvariantGlobalization=false), the values are formatted with the data of these cultures.
            try
            {
                string number = 1234.5.ToString("N2", CultureInfo.GetCultureInfo("de-DE"));
                string date = new DateTime(2026, 12, 21).ToString("D", CultureInfo.GetCultureInfo("ja-JP"));
                return $"{CultureInfo.CurrentCulture.Name}|{number}|{date}";
            }
            catch (CultureNotFoundException)
            {
                return $"{CultureInfo.CurrentCulture.Name}|invariant";
            }
        }

        if (uri.AbsolutePath != "/fetch")
        {
            return "Hello from .NET";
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
