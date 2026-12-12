// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;

[assembly: SupportedOSPlatform("browser")]

namespace GcBenchWorkers;

// A GC workload for Cloudflare Workers: a JSON API whose isolate serves many requests. Each "/api" request parses a
// JSON order, prices a page of orders and returns it as JSON, and keeps a few results in a cache that is shared by
// later requests, so old objects die in random order as in a long-lived service. Every 50th request also builds a
// large report. "/stats" returns a "RESULT key=value ..." line; "run-in-workerd.mjs" drives it.
internal static partial class Program
{
    private const int MaxRequests = 100_000;
    private const int CacheSize = 2000;

    private static readonly double[] s_handlerMs = new double[MaxRequests];
    private static readonly double[] s_requestPauseMs = new double[MaxRequests];
    private static readonly Dictionary<int, Order> s_cache = new();
    private static readonly Random s_random = new(42);
    private static int s_requests;
    private static long s_lastGcIndex;
    private static double s_maxPauseMs;
    private static long s_peakSbrk;
    private static long s_reportBytes;

    private static int Main() => 0;

    [JSExport]
    internal static string Handle(string path)
    {
        if (path == "/stats")
        {
            return Stats();
        }

        long start = Stopwatch.GetTimestamp();
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();
        string response = path == "/api" ? Api() : "Hello from .NET";
        double pauseMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
        double handlerMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

        if (s_requests < MaxRequests)
        {
            s_handlerMs[s_requests] = handlerMs;
            s_requestPauseMs[s_requests] = pauseMs;
            s_requests++;
        }
        Sample();
        return response;
    }

    private const string RequestJson =
        """{"customer":"customer-1234","currency":"EUR","lines":[{"sku":"SKU-001","quantity":3,"price":12.5},""" +
        """{"sku":"SKU-002","quantity":1,"price":99.99},{"sku":"SKU-003","quantity":12,"price":1.25},""" +
        """{"sku":"SKU-004","quantity":2,"price":45.0},{"sku":"SKU-005","quantity":5,"price":7.75}],"note":"Leave at the door"}""";

    private static string Api()
    {
        OrderRequest request = JsonSerializer.Deserialize(RequestJson, ApiContext.Default.OrderRequest)!;

        var orders = new List<Order>(50);
        for (int i = 0; i < 50; i++)
        {
            int id = s_random.Next(100_000);
            var lines = request.Lines.Select(l => new OrderLine(l.Sku + "-" + id, l.Quantity + i % 3, l.Price * (1 + i % 5 / 10.0))).ToList();
            orders.Add(new Order(id, $"{request.Customer}-{i}", request.Currency, lines, lines.Sum(l => l.Quantity * l.Price), DateTime.UnixEpoch.AddSeconds(id).ToString("O")));
        }

        // A cache of recent orders: random entries are replaced, so cached objects die out of order.
        for (int i = 0; i < 5; i++)
        {
            Order order = orders[s_random.Next(orders.Count)];
            if (s_cache.Count >= CacheSize)
            {
                s_cache.Remove(s_cache.Keys.ElementAt(s_random.Next(s_cache.Count)));
            }
            s_cache[order.Id] = order;
        }

        if (s_requests % 50 == 49)
        {
            // A report: a large buffer that lives for one request.
            var report = new byte[128 * 1024 + s_random.Next(64 * 1024)];
            report[s_random.Next(report.Length)] = 1;
            s_reportBytes += report.Length;
        }

        return JsonSerializer.Serialize(new OrderPage(orders, orders.Sum(o => o.Total), s_cache.Count), ApiContext.Default.OrderPage);
    }

    private static void Sample()
    {
        s_peakSbrk = Math.Max(s_peakSbrk, Native.HeapEnd());
        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
        if (info.Index != s_lastGcIndex)
        {
            s_lastGcIndex = info.Index;
            s_maxPauseMs = Math.Max(s_maxPauseMs, info.PauseDurations[0].TotalMilliseconds);
        }
    }

    private static string Stats()
    {
        // The first request starts the runtime; it is reported by the driver. workerd rounds the clock to whole
        // milliseconds, so the mean is more telling than the percentiles there.
        double[] handler = s_handlerMs.Skip(1).Take(s_requests - 1).OrderBy(x => x).ToArray();
        double[] pauses = s_requestPauseMs.Skip(1).Take(s_requests - 1).ToArray();
        double Percentile(double p) => handler.Length == 0 ? 0 : handler[Math.Min(handler.Length - 1, (int)(p * handler.Length))];
        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
        bool markSweep = GC.GetConfigurationVariables().TryGetValue("WasmMarkSweep", out object? value) && value is true;
        return $"RESULT collector={(markSweep ? "marksweep" : "workstation")} requests={s_requests} " +
               $"handler_mean_ms={(handler.Length == 0 ? 0 : handler.Average()):F3} handler_p50_ms={Percentile(0.5):F3} handler_p99_ms={Percentile(0.99):F3} handler_max_ms={Percentile(1):F2} " +
               $"handler_over_10ms={handler.Count(x => x > 10)} request_pause_max_ms={(pauses.Length == 0 ? 0 : pauses.Max()):F2} " +
               $"pause_max_ms={s_maxPauseMs:F2} pause_total_ms={GC.GetTotalPauseDuration().TotalMilliseconds:F1} " +
               $"gc0={GC.CollectionCount(0)} gc1={GC.CollectionCount(1)} gc2={GC.CollectionCount(2)} " +
               $"heap_kb={info.HeapSizeBytes / 1024} committed_kb={info.TotalCommittedBytes / 1024} frag_kb={info.FragmentedBytes / 1024} " +
               $"allocated_mb={GC.GetTotalAllocatedBytes() / (1024 * 1024)} cache={s_cache.Count} report_mb={s_reportBytes / (1024 * 1024)} " +
               $"sbrk_kb={Native.HeapEnd() / 1024} sbrk_peak_kb={s_peakSbrk / 1024}";
    }
}

internal static class Native
{
    // Emscripten's sbrk: the end of the malloc heap, the high-water mark of linear memory.
    [DllImport("*")]
    private static extern nint sbrk(nint increment);

    public static long HeapEnd() => sbrk(0);
}

internal sealed record OrderRequest(string Customer, string Currency, List<OrderLine> Lines, string? Note);
internal sealed record OrderLine(string Sku, int Quantity, double Price);
internal sealed record Order(int Id, string Customer, string Currency, List<OrderLine> Lines, double Total, string Created);
internal sealed record OrderPage(List<Order> Orders, double Total, int Cached);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OrderRequest))]
[JsonSerializable(typeof(OrderPage))]
internal sealed partial class ApiContext : JsonSerializerContext;
