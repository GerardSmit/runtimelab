// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;

[assembly: SupportedOSPlatform("browser")]

namespace HttpBench;

// The request handler of the HTTP benchmark Worker ("workers-entry.mjs" is the JS side, "js-worker.mjs" the same
// Worker in JS):
// - "/plaintext" returns a fixed string;
// - "/json" serializes a small object with source-generated JSON;
// - "/compute" parses a ~10 KB JSON array of items, groups it by tag with LINQ and returns a summary with some string work;
// - "/__stats" returns this isolate's linear memory, request count, GC counts and managed heap.
internal static partial class Program
{
    private static int s_requests;

    private static int Main() => 0;

    [JSExport]
    internal static string Handle(string method, string path, string body)
    {
        s_requests++;
        return path switch
        {
            "/plaintext" => "Hello, World!",
            "/json" => JsonSerializer.Serialize(new Message("Hello, World!", s_requests), BenchContext.Default.Message),
            "/compute" => Compute(body),
            "/__stats" => Stats(),
            _ => "",
        };
    }

    private static string Compute(string body)
    {
        Item[] items = JsonSerializer.Deserialize(body, BenchContext.Default.ItemArray) ?? [];

        List<TagSummary> tags = items
            .GroupBy(item => item.Tag)
            .Select(group => new TagSummary(
                group.Key,
                group.Count(),
                Math.Round(group.Sum(item => item.Price * item.Quantity), 2),
                string.Join(",", group.Select(item => item.Name).Order(StringComparer.Ordinal).Take(3).Select(name => name.ToUpperInvariant()))))
            .OrderByDescending(tag => tag.Total)
            .ThenBy(tag => tag.Tag, StringComparer.Ordinal)
            .ToList();

        string longest = items.Length == 0 ? "" : items.MaxBy(item => item.Name.Length)!.Name;
        return JsonSerializer.Serialize(new Summary(items.Length, tags, longest.Replace('-', ' ').Trim()), BenchContext.Default.Summary);
    }

    private static string Stats()
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
        bool markSweep = GC.GetConfigurationVariables().TryGetValue("WasmMarkSweep", out object? value) && value is true;
        return JsonSerializer.Serialize(new Stats(
            Native.HeapEnd(), s_requests, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            info.HeapSizeBytes, info.TotalCommittedBytes, GC.GetTotalAllocatedBytes(), markSweep), BenchContext.Default.Stats);
    }
}

internal static class Native
{
    // Emscripten's sbrk: the end of the malloc heap, which is the size of linear memory that the app has used.
    [DllImport("*")]
    private static extern nint sbrk(nint increment);

    public static long HeapEnd() => sbrk(0);
}

internal sealed record Message(string Text, int Count);

internal sealed record Item(int Id, string Tag, string Name, double Price, int Quantity);

internal sealed record TagSummary(string Tag, int Count, double Total, string Names);

internal sealed record Summary(int Items, List<TagSummary> Tags, string Longest);

internal sealed record Stats(long LinearMemoryBytes, int Requests, int Gc0, int Gc1, int Gc2, long HeapBytes, long CommittedBytes, long AllocatedBytes, bool MarkSweep);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Message))]
[JsonSerializable(typeof(Item[]))]
[JsonSerializable(typeof(Summary))]
[JsonSerializable(typeof(Stats))]
internal sealed partial class BenchContext : JsonSerializerContext;
