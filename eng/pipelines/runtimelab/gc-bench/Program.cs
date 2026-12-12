// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

// GC workloads for comparing garbage collector setups on WebAssembly. Each workload prints one
// "RESULT key=value ..." line that the driver script (run-gc-bench.ps1) collects. The numbers come
// from the GC's own counters and from the end of the malloc heap (sbrk), which on WebAssembly is
// the high-water mark of linear memory: linear memory never shrinks.
internal static unsafe class Program
{
    private static int Main(string[] args)
    {
        string workload = args.Length > 0 ? args[0] : "alloc";
        int scale = args.Length > 1 ? int.Parse(args[1]) : 1;

        var stats = new GcStats();
        var sw = Stopwatch.StartNew();
        long check = workload switch
        {
            // Startup only: what an application costs before it does anything.
            "hello" => Console.Out.FormatProvider is null ? 0 : 1,
            "alloc" => AllocWorkload.Run(scale, stats),
            "frag" => FragmentationWorkload.Run(scale, stats),
            "retention" => RetentionWorkload.Run(scale, stats),
            "ui" => UiWorkload.Run(scale, stats),
            "pins" => PinWorkload.Run(scale, stats),
            "api" => ApiWorkload.Run(scale, stats),
            _ => throw new ArgumentException($"Unknown workload '{workload}'"),
        };
        sw.Stop();
        stats.Sample();

        GCMemoryInfo? info = GcStats.TryGetInfo();
        Console.WriteLine(
            $"RESULT workload={workload} scale={scale} check={check} ms={sw.ElapsedMilliseconds} " +
            $"gc0={GC.CollectionCount(0)} gc1={GC.CollectionCount(1)} gc2={GC.CollectionCount(2)} " +
            $"pause_total_ms={GC.GetTotalPauseDuration().TotalMilliseconds:F1} " +
            $"pause_max_ms={stats.MaxPauseMs:F2} pause_p95_ms={stats.Percentile(0.95):F2} pause_p99_ms={stats.Percentile(0.99):F2} pauses_seen={stats.PauseCount} " +
            $"pinned_max={stats.MaxPinned} promoted_max_kb={stats.MaxPromotedBytes / 1024} " +
            $"heap_peak_kb={stats.MaxHeapSize / 1024} committed_peak_kb={stats.MaxCommitted / 1024} " +
            $"frag_peak_kb={stats.MaxFragmented / 1024} heap_end_kb={(info?.HeapSizeBytes ?? 0) / 1024} " +
            $"committed_end_kb={(info?.TotalCommittedBytes ?? 0) / 1024} frag_end_kb={(info?.FragmentedBytes ?? 0) / 1024} " +
            $"allocated_mb={GC.GetTotalAllocatedBytes() / (1024 * 1024)} " +
            $"sbrk_kb={Native.HeapEnd() / 1024}");
        return 100;
    }
}

// Collects per-GC numbers by looking at the last GC's info whenever the GC index has moved. GCs
// that happen between two samples are only counted in the totals (GC.GetTotalPauseDuration).
internal sealed class GcStats
{
    private long _lastIndex;
    private readonly List<double> _pauses = new();

    public double MaxPauseMs;
    public long MaxPinned, MaxPromotedBytes, MaxHeapSize, MaxCommitted, MaxFragmented;
    public int PauseCount => _pauses.Count;

    // Other runtimes (Mono) do not support the per-GC information; only the totals are reported then.
    private static bool s_infoNotSupported;

    public static GCMemoryInfo? TryGetInfo()
    {
        if (s_infoNotSupported)
        {
            return null;
        }
        try
        {
            return GC.GetGCMemoryInfo(GCKind.Any);
        }
        catch (PlatformNotSupportedException)
        {
            s_infoNotSupported = true;
            return null;
        }
    }

    public void Sample()
    {
        if (TryGetInfo() is not GCMemoryInfo info || info.Index == _lastIndex)
        {
            return;
        }
        _lastIndex = info.Index;

        double pause = info.PauseDurations[0].TotalMilliseconds;
        _pauses.Add(pause);
        MaxPauseMs = Math.Max(MaxPauseMs, pause);
        MaxPinned = Math.Max(MaxPinned, info.PinnedObjectsCount);
        MaxPromotedBytes = Math.Max(MaxPromotedBytes, info.PromotedBytes);
        MaxHeapSize = Math.Max(MaxHeapSize, info.HeapSizeBytes);
        MaxCommitted = Math.Max(MaxCommitted, info.TotalCommittedBytes);
        MaxFragmented = Math.Max(MaxFragmented, info.FragmentedBytes);
    }

    public double Percentile(double p)
    {
        if (_pauses.Count == 0)
        {
            return 0;
        }
        double[] sorted = _pauses.OrderBy(x => x).ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
    }
}

internal static unsafe class Native
{
    // Both wasi-libc and Emscripten provide sbrk; the GC heap and everything else is malloc'd.
    [DllImport("*")]
    private static extern nint sbrk(nint increment);

    public static long HeapEnd()
    {
        try
        {
            return OperatingSystem.IsBrowser() || OperatingSystem.IsWasi() ? sbrk(0) : 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not linked statically (other runtimes): the host reports the memory size instead.
            return 0;
        }
    }
}

// Allocation-heavy: binary trees (many short-lived small objects next to a long-lived tree) and
// string building. Mostly measures allocation and gen0 collection throughput.
internal static class AllocWorkload
{
    private sealed class Node
    {
        public Node? Left, Right;
    }

    private static Node Build(int depth) =>
        depth == 0 ? new Node() : new Node { Left = Build(depth - 1), Right = Build(depth - 1) };

    private static int Count(Node n) => n.Left is null ? 1 : 1 + Count(n.Left) + Count(n.Right!);

    public static long Run(int scale, GcStats stats)
    {
        long check = 0;
        Node longLived = Build(16);
        for (int iteration = 0; iteration < 20 * scale; iteration++)
        {
            for (int depth = 4; depth <= 14; depth += 2)
            {
                int trees = 1 << (14 - depth + 4);
                for (int i = 0; i < trees; i++)
                {
                    check += Count(Build(depth));
                }
                stats.Sample();
            }

            var sb = new StringBuilder();
            for (int i = 0; i < 20_000; i++)
            {
                sb.Clear().Append("item ").Append(i).Append(' ').Append(i * 7);
                check += sb.ToString().Length;
            }
            stats.Sample();
        }
        return check + Count(longLived);
    }
}

// Long-running mixed heap: a cache of objects of very different sizes (including LOH-sized
// arrays) whose entries are replaced at random, so the heap keeps fragmenting. Measures how far
// the committed heap and linear memory grow beyond the live data.
internal static class FragmentationWorkload
{
    public static long Run(int scale, GcStats stats)
    {
        var random = new Random(42);
        const int Slots = 4096;
        var cache = new object[Slots];
        long live = 0;
        long check = 0;

        for (int step = 0; step < 400_000 * scale; step++)
        {
            int slot = random.Next(Slots);
            int kind = random.Next(100);
            object value = kind switch
            {
                < 60 => new byte[random.Next(16, 256)],
                < 85 => new int[random.Next(64, 2048)],
                < 97 => new string('x', random.Next(32, 4096)),
                _ => new long[random.Next(11_000, 64_000)], // LOH (> 85000 bytes)
            };
            live += Size(value) - Size(cache[slot]);
            cache[slot] = value;
            check += slot;

            // A short-lived temporary list per step, like a request or a frame would produce.
            if ((step & 15) == 0)
            {
                var temp = new List<string>();
                for (int i = 0; i < 32; i++)
                {
                    temp.Add(i.ToString());
                }
                check += temp.Count;
            }

            if ((step & 1023) == 0)
            {
                stats.Sample();
            }
        }

        Console.WriteLine($"INFO live_kb={live / 1024}");
        return check;
    }

    private static long Size(object? o) => o switch
    {
        null => 0,
        byte[] a => a.Length,
        int[] a => a.Length * 4L,
        long[] a => a.Length * 8L,
        string s => s.Length * 2L,
        _ => 0,
    };
}

// False retention: each round builds a large graph, drops it, then keeps running for a while.
// A precise GC frees every dropped graph; with conservative stack scanning a graph stays alive
// while a stale shadow stack slot or a pointer-sized integer still refers into it. The workload
// reports how many of the dropped graphs a full blocking GC could not free.
internal static class RetentionWorkload
{
    private sealed class Chunk
    {
        public Chunk? Next;
        public byte[] Payload = new byte[4000];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Chunk BuildGraph(int chunks)
    {
        Chunk? head = null;
        for (int i = 0; i < chunks; i++)
        {
            head = new Chunk { Next = head };
        }
        return head!;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Touch(Chunk c) => c.Payload.Length;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Churn(int iterations)
    {
        long sum = 0;
        for (int i = 0; i < iterations; i++)
        {
            sum += new byte[64].Length;
        }
        return sum;
    }

    // The graph is live across the call to Touch, so it is spilled to the shadow stack; the slot
    // keeps its value until the frame is popped, while Churn and the GCs below it run.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StaleSlot(List<WeakReference> weak, int chunks)
    {
        Chunk graph = BuildGraph(chunks);
        int n = Touch(graph);
        n += Touch(graph);
        weak.Add(new WeakReference(graph));
        graph = null!;

        long r = Churn(200_000) + n;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        // Checked while this frame (and its shadow stack slots) is still live.
        s_retained += weak[^1].IsAlive ? 1 : 0;
        return r;
    }

    // Integers live into a handler are kept on the shadow stack; one that happens to hold an
    // address inside the dropped graph pins and retains the whole graph.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe long IntegerLooksLikePointer(List<WeakReference> weak, int chunks)
    {
        nint address = AddressOfGraph(weak, chunks);
        long r = 0;
        try
        {
            r = Churn(200_000);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            s_retained += weak[^1].IsAlive ? 1 : 0;
        }
        catch (Exception) when (address != 0)
        {
            // A filter runs on the frame of this method, so the value it reads lives on the shadow stack.
            r = -1;
        }
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe nint AddressOfGraph(List<WeakReference> weak, int chunks)
    {
        Chunk graph = BuildGraph(chunks);
        weak.Add(new WeakReference(graph));
        // Only the number is kept (the address of the head of the graph): the graph itself is
        // unreachable after this method returns.
        return Unsafe.As<Chunk, nint>(ref graph);
    }

    private static int s_retained;

    public static long Run(int scale, GcStats stats)
    {
        var staleWeak = new List<WeakReference>();
        var intWeak = new List<WeakReference>();
        long check = 0;
        int rounds = 10 * scale;
        int staleAlive = 0, intAlive = 0;
        for (int i = 0; i < rounds; i++)
        {
            s_retained = 0;
            check += StaleSlot(staleWeak, 1000);
            staleAlive += s_retained;
            s_retained = 0;
            check += IntegerLooksLikePointer(intWeak, 1000);
            intAlive += s_retained;
            stats.Sample();
        }

        // Once the frames are gone, nothing may be left.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int leaked = staleWeak.Count(w => w.IsAlive) + intWeak.Count(w => w.IsAlive);
        Console.WriteLine($"INFO retained_stale_slot={staleAlive}/{rounds} retained_integer={intAlive}/{rounds} retained_after_return={leaked} graph_kb={1000 * 4000 / 1024}");
        return check;
    }
}

// A UI-like workload: a component tree with dictionaries of attributes, string formatting, LINQ
// and diffing against the previous render, re-rendered many times. Roughly what a large Blazor
// page does per render, without the browser.
internal static class UiWorkload
{
    private sealed record Element(string Tag, Dictionary<string, string> Attributes, List<Element> Children, string? Text);

    private static Element Render(int rows, int frame)
    {
        var table = new Element("table", new() { ["class"] = "grid" }, new(), null);
        for (int r = 0; r < rows; r++)
        {
            var row = new Element("tr", new() { ["key"] = r.ToString(), ["class"] = (r + frame) % 2 == 0 ? "even" : "odd" }, new(), null);
            for (int c = 0; c < 6; c++)
            {
                string text = c switch
                {
                    0 => $"Row {r}",
                    1 => DateTime.UnixEpoch.AddDays(r + frame).ToString("yyyy-MM-dd"),
                    2 => ((r * 31 + frame) % 100 - 20).ToString() + " C",
                    3 => ((r * 7 + frame) % 3 == 0 ? "Sunny" : "Cloudy"),
                    _ => (r * c + frame).ToString("N0"),
                };
                row.Children.Add(new Element("td", new(), new(), text));
            }
            table.Children.Add(row);
        }
        return table;
    }

    private static int Diff(Element? before, Element after)
    {
        if (before is null || before.Tag != after.Tag)
        {
            return 1 + after.Children.Sum(c => Diff(null, c));
        }
        int changes = before.Text == after.Text ? 0 : 1;
        changes += after.Attributes.Count(kv => !before.Attributes.TryGetValue(kv.Key, out string? v) || v != kv.Value);
        for (int i = 0; i < after.Children.Count; i++)
        {
            changes += Diff(i < before.Children.Count ? before.Children[i] : null, after.Children[i]);
        }
        return changes;
    }

    public static long Run(int scale, GcStats stats)
    {
        // Long-lived application state, as a large app would have.
        var state = Enumerable.Range(0, 50_000).ToDictionary(i => $"key{i}", i => new int[i % 32 + 1]);
        long check = state.Count;
        Element? previous = null;
        for (int frame = 0; frame < 200 * scale; frame++)
        {
            Element current = Render(1000, frame);
            check += Diff(previous, current);
            previous = current;
            stats.Sample();
        }
        return check;
    }
}

// Pinning pressure: short-lived objects that are referenced from the stack across calls that
// allocate. Every such object is pinned by conservative scanning, so gen0 cannot be compacted
// around them. Measures how much that costs (pins per GC, promoted and fragmented bytes).
internal static class PinWorkload
{
    private sealed class Item
    {
        public int Value;
        public string Name = "";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int depth)
    {
        // Each frame holds two objects on its shadow frame across the recursive call.
        var a = new Item { Value = depth, Name = depth.ToString() };
        var b = new byte[256];
        int r = depth == 0 ? Churn() : Recurse(depth - 1);
        return r + a.Value + a.Name.Length + b.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Churn()
    {
        int sum = 0;
        for (int i = 0; i < 2000; i++)
        {
            sum += new Item { Value = i }.Value & 1;
        }
        return sum;
    }

    public static long Run(int scale, GcStats stats)
    {
        long check = 0;
        for (int i = 0; i < 2000 * scale; i++)
        {
            check += Recurse(200);
            stats.Sample();
        }
        return check;
    }
}

// The request loop of gc-bench-workers as a console workload: each request parses a JSON order, builds and
// serializes a page of 50 orders, and replaces random entries in a 2,000-entry cache that all requests share;
// every 50th request also allocates a large report. Reports the time per request, which the clock of workerd
// is too coarse for.
internal static class ApiWorkload
{
    private sealed record OrderLine(string Sku, int Quantity, double Price);
    private sealed record OrderRequest(string Customer, string Currency, List<OrderLine> Lines, string? Note);
    private sealed record Order(int Id, string Customer, string Currency, List<OrderLine> Lines, double Total, string Created);
    private sealed record OrderPage(List<Order> Orders, double Total, int Cached);

    private const string RequestJson =
        """{"Customer":"customer-1234","Currency":"EUR","Lines":[{"Sku":"SKU-001","Quantity":3,"Price":12.5},""" +
        """{"Sku":"SKU-002","Quantity":1,"Price":99.99},{"Sku":"SKU-003","Quantity":12,"Price":1.25},""" +
        """{"Sku":"SKU-004","Quantity":2,"Price":45.0},{"Sku":"SKU-005","Quantity":5,"Price":7.75}],"Note":"Leave at the door"}""";

    public static long Run(int scale, GcStats stats)
    {
        var random = new Random(42);
        var cache = new Dictionary<int, Order>();
        int requests = 10_000 * scale;
        var times = new double[requests];
        long check = 0;
        for (int r = 0; r < requests; r++)
        {
            long start = Stopwatch.GetTimestamp();
            check += Request(r, random, cache).Length;
            times[r] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            stats.Sample();
        }
        Array.Sort(times);
        Console.WriteLine($"INFO request_mean_ms={times.Average():F4} request_p50_ms={times[requests / 2]:F4} " +
                          $"request_p99_ms={times[(int)(requests * 0.99)]:F3} request_max_ms={times[^1]:F2} " +
                          $"requests_over_10ms={times.Count(t => t > 10)}");
        return check;
    }

    private static string Request(int r, Random random, Dictionary<int, Order> cache)
    {
        // Hand-written parsing and formatting stand in for System.Text.Json, which the workload otherwise
        // doesn't need; the allocation pattern (strings, lists and records per order) is the same.
        var lines = new List<OrderLine>();
        foreach (string part in RequestJson.Split("{\"Sku\":")[1..])
        {
            string[] fields = part.Split(',');
            lines.Add(new OrderLine(fields[0].Trim('"'), int.Parse(fields[1].Split(':')[1]), double.Parse(fields[2].Split(':')[1].TrimEnd('}', ']'))));
        }
        var request = new OrderRequest("customer-1234", "EUR", lines, "Leave at the door");

        var orders = new List<Order>(50);
        for (int i = 0; i < 50; i++)
        {
            int id = random.Next(100_000);
            var orderLines = request.Lines.Select(l => new OrderLine(l.Sku + "-" + id, l.Quantity + i % 3, l.Price * (1 + i % 5 / 10.0))).ToList();
            orders.Add(new Order(id, $"{request.Customer}-{i}", request.Currency, orderLines, orderLines.Sum(l => l.Quantity * l.Price), DateTime.UnixEpoch.AddSeconds(id).ToString("O")));
        }

        for (int i = 0; i < 5; i++)
        {
            Order order = orders[random.Next(orders.Count)];
            if (cache.Count >= 2000)
                cache.Remove(cache.Keys.ElementAt(random.Next(cache.Count)));
            cache[order.Id] = order;
        }

        if (r % 50 == 49)
        {
            var report = new byte[128 * 1024 + random.Next(64 * 1024)];
            report[random.Next(report.Length)] = 1;
        }

        var json = new StringBuilder();
        json.Append("{\"orders\":[");
        foreach (Order o in orders)
        {
            json.Append("{\"id\":").Append(o.Id).Append(",\"customer\":\"").Append(o.Customer).Append("\",\"lines\":[");
            foreach (OrderLine l in o.Lines)
                json.Append("{\"sku\":\"").Append(l.Sku).Append("\",\"quantity\":").Append(l.Quantity).Append(",\"price\":").Append(l.Price).Append("},");
            json.Append("],\"total\":").Append(o.Total).Append(",\"created\":\"").Append(o.Created).Append("\"},");
        }
        json.Append("],\"cached\":").Append(cache.Count).Append('}');
        return json.ToString();
    }
}
