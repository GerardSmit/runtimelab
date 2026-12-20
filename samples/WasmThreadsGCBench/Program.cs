// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Threading;

// GC pauses of a threaded app shaped like a game: a main loop ticking every 16 ms, worker
// threads which allocate, and a large graph of long-lived objects which keeps changing.
// "frames" mode measures pauses and missed frames; "barrier" mode the cost of reference stores.
public static class Program
{
    private sealed class Node
    {
        public Node Left;
        public Node Right;
        public int[] Payload;
        public int Value;
    }

    private static Node[] s_live;
    private static int s_stop;

    public static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "frames";
        Console.WriteLine($"mode={mode} concurrent={GCSettings.LatencyMode == GCLatencyMode.Interactive} server={GCSettings.IsServerGC} " +
            $"processors={Environment.ProcessorCount} latency={GCSettings.LatencyMode}");
        return mode switch
        {
            "frames" => Frames(
                liveMiB: args.Length > 1 ? int.Parse(args[1]) : 200,
                workers: args.Length > 2 ? int.Parse(args[2]) : 3,
                seconds: args.Length > 3 ? int.Parse(args[3]) : 20,
                workerMiBPerSecond: args.Length > 4 ? int.Parse(args[4]) : 40,
                replaceEvery: args.Length > 5 ? int.Parse(args[5]) : 1),
            "barrier" => Barrier(liveMiB: args.Length > 1 ? int.Parse(args[1]) : 200),
            _ => 1,
        };
    }

    // About 100 bytes of heap per node on wasm32: the node (24) and its payload (12 + 4 * 16).
    private static void BuildLiveGraph(int liveMiB)
    {
        int count = (int)((long)liveMiB * 1024 * 1024 / 100);
        var live = new Node[count];
        for (int i = 0; i < count; i++)
        {
            live[i] = new Node { Value = i, Payload = new int[16] };
        }
        var random = new Random(1);
        for (int i = 0; i < count; i++)
        {
            live[i].Left = live[random.Next(count)];
            live[i].Right = live[random.Next(count)];
        }
        s_live = live;
        GC.Collect();
        GC.Collect();
    }

    private static Node NewNode(Random random, Node[] live, int value)
    {
        return new Node { Value = value, Payload = new int[16], Left = live[random.Next(live.Length)], Right = live[random.Next(live.Length)] };
    }

    private static int Frames(int liveMiB, int workers, int seconds, int workerMiBPerSecond, int replaceEvery)
    {
        var setup = Stopwatch.StartNew();
        BuildLiveGraph(liveMiB);
        Console.WriteLine($"live graph: {s_live.Length} nodes, {GC.GetTotalMemory(false) >> 20} MiB, built in {setup.ElapsedMilliseconds} ms");

        var pauses = new List<(long Index, int Generation, bool Concurrent, double PauseMs)>();
        // Leave out the GCs of the setup.
        var seen = new HashSet<long>();
        foreach (GCKind kind in new[] { GCKind.Ephemeral, GCKind.FullBlocking, GCKind.Background })
            seen.Add(GC.GetGCMemoryInfo(kind).Index);
        long gcBefore = GC.CollectionCount(0);
        long gen2Before = GC.CollectionCount(2);
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();

        // Polls the most recent GC of each kind; a GC is missed only if two of a kind end between polls.
        var sampler = new Thread(() =>
        {
            GCKind[] kinds = { GCKind.Ephemeral, GCKind.FullBlocking, GCKind.Background };
            while (Volatile.Read(ref s_stop) == 0)
            {
                foreach (GCKind kind in kinds)
                {
                    GCMemoryInfo info = GC.GetGCMemoryInfo(kind);
                    if (info.Index != 0 && seen.Add(info.Index))
                    {
                        foreach (TimeSpan pause in info.PauseDurations)
                        {
                            if (pause > TimeSpan.Zero)
                                pauses.Add((info.Index, info.Generation, info.Concurrent, pause.TotalMilliseconds));
                        }
                    }
                }
                Thread.Sleep(0);
            }
        });

        long allocated = 0;
        var threads = new Thread[workers];
        for (int w = 0; w < workers; w++)
        {
            int index = w;
            threads[w] = new Thread(() =>
            {
                var random = new Random(100 + index);
                Node[] live = s_live;
                long bytesPerMs = (long)workerMiBPerSecond * 1024 * 1024 / 1000;
                var clock = Stopwatch.StartNew();
                long done = 0;
                var scratch = new List<object>();
                while (Volatile.Read(ref s_stop) == 0)
                {
                    // Short-lived work: about 1 KiB per step, most of it garbage at once.
                    scratch.Clear();
                    for (int i = 0; i < 8; i++)
                        scratch.Add(new int[24]);
                    scratch.Add(new string('x', 64));
                    // Every "replaceEvery" steps, a long-lived node is replaced: the new one lives long
                    // enough to reach gen2 and the old one becomes garbage, so gen2 grows and full GCs run.
                    if (done % replaceEvery == 0)
                    {
                        int slot = random.Next(live.Length);
                        live[slot] = NewNode(random, live, slot);
                        live[random.Next(live.Length)].Left = live[slot];
                    }
                    done++;
                    if (done % 64 == 0 && done * 1024 > clock.ElapsedMilliseconds * bytesPerMs)
                        Thread.Sleep(1);
                }
                Interlocked.Add(ref allocated, done * 1024);
            });
        }

        sampler.Start();
        foreach (Thread thread in threads)
            thread.Start();

        // The main loop: each frame updates entities (reference stores into old objects and a few
        // allocations), then sleeps until the next 16 ms tick. A frame misses when it ends after its tick.
        const double FrameMs = 1000.0 / 60;
        var frameTimes = new List<double>();
        var lateness = new List<double>();
        int missed = 0;
        var entities = new Node[4096];
        var frameRandom = new Random(7);
        var run = Stopwatch.StartNew();
        double nextTick = 0;
        while (run.Elapsed.TotalSeconds < seconds)
        {
            double start = run.Elapsed.TotalMilliseconds;
            for (int i = 0; i < entities.Length; i++)
            {
                Node node = s_live[frameRandom.Next(s_live.Length)];
                node.Right = entities[i];
                entities[i] = (i & 63) == 0 ? new Node { Value = i, Payload = new int[4] } : node;
            }
            double end = run.Elapsed.TotalMilliseconds;
            frameTimes.Add(end - start);
            double deadline = nextTick + FrameMs;
            lateness.Add(Math.Max(0, end - deadline));
            if (end > deadline)
                missed++;
            nextTick = Math.Max(deadline, end);
            double wait = nextTick - run.Elapsed.TotalMilliseconds;
            if (wait > 1)
                Thread.Sleep((int)wait);
            while (run.Elapsed.TotalMilliseconds < nextTick)
                Thread.SpinWait(20);
        }

        Volatile.Write(ref s_stop, 1);
        foreach (Thread thread in threads)
            thread.Join();
        sampler.Join();

        long gcs = GC.CollectionCount(0) - gcBefore;
        long gen2s = GC.CollectionCount(2) - gen2Before;
        double totalPauseMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
        var pauseMs = pauses.ConvertAll(p => p.PauseMs);
        int background = 0, blockingGen2 = 0;
        var seenGen2 = new HashSet<long>();
        foreach (var p in pauses)
        {
            if (p.Generation == 2 && seenGen2.Add(p.Index))
            {
                if (p.Concurrent) background++; else blockingGen2++;
            }
        }

        Console.WriteLine($"frames={frameTimes.Count} missed={missed} ({100.0 * missed / frameTimes.Count:F1}%) " +
            $"frameWork p50={Percentile(frameTimes, 50):F2} p99={Percentile(frameTimes, 99):F2} max={Percentile(frameTimes, 100):F2} ms " +
            $"late p99={Percentile(lateness, 99):F2} max={Percentile(lateness, 100):F2} ms");
        Console.WriteLine($"gcs={gcs} gen2={gen2s} (background {background}, blocking {blockingGen2} seen) pausesSeen={pauseMs.Count} " +
            $"pause p50={Percentile(pauseMs, 50):F2} p99={Percentile(pauseMs, 99):F2} max={Percentile(pauseMs, 100):F2} ms " +
            $"totalPause={totalPauseMs:F0} ms allocated={Interlocked.Read(ref allocated) >> 20} MiB heap={GC.GetTotalMemory(false) >> 20} MiB");
        GC.KeepAlive(entities);
        return 100;
    }

    // Reference stores into a few thousand old objects, which stay in the cache so the cost of the
    // barrier shows, timed in chunks. The large graph only makes each background GC take a while.
    // With write watch on, the stores during a background GC also dirty pages and order themselves
    // with a fence. Reports ns per store with no GC running and during background GCs.
    private static int Barrier(int liveMiB)
    {
        BuildLiveGraph(liveMiB);
        Node[] live = s_live;
        var hot = new Node[4096];
        for (int i = 0; i < hot.Length; i++)
            hot[i] = live[i * (live.Length / hot.Length)];
        var young = new Node[1024];
        for (int i = 0; i < young.Length; i++)
            young[i] = new Node();

        const int Chunk = 1 << 16;
        double Run(int round)
        {
            var sw = Stopwatch.StartNew();
            uint x = (uint)round * 2654435761u + 1;
            for (int i = 0; i < Chunk; i++)
            {
                x = x * 1664525u + 1013904223u;
                Node node = hot[x & 4095];
                // Old into old, null, and young into old (card marking).
                switch (i & 3)
                {
                    case 0: node.Left = hot[(x >> 12) & 4095]; break;
                    case 1: node.Right = null; break;
                    default: node.Right = young[i & 1023]; break;
                }
            }
            return sw.Elapsed.TotalMilliseconds * 1e6 / Chunk;
        }

        for (int i = 0; i < 100; i++)
            Run(i);
        var idle = new List<double>();
        for (int i = 0; i < 1000; i++)
            idle.Add(Run(i));

        // The first chunk of each background GC also holds its first pause, so it is left out.
        var during = new List<double>();
        int backgroundGCs = 0;
        bool concurrent = GCSettings.LatencyMode == GCLatencyMode.Interactive;
        for (int gc = 0; gc < 5 && concurrent; gc++)
        {
            long before = GC.GetGCMemoryInfo(GCKind.Background).Index;
            GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            Run(0);
            for (int round = 1; GC.GetGCMemoryInfo(GCKind.Background).Index == before && round < 1000000; round++)
            {
                double ns = Run(round);
                if (GC.GetGCMemoryInfo(GCKind.Background).Index == before)
                    during.Add(ns);
            }
            if (GC.GetGCMemoryInfo(GCKind.Background).Index != before)
                backgroundGCs++;
        }

        Console.WriteLine($"store ns: idle p50={Percentile(idle, 50):F2} min={Percentile(idle, 0):F2}; " +
            $"during background GC ({backgroundGCs} GCs, {during.Count} chunks) p50={Percentile(during, 50):F2} min={Percentile(during, 0):F2}");
        GC.KeepAlive(young);
        return 100;
    }
    private static double Percentile(List<double> values, double percentile)
    {
        if (values.Count == 0)
            return double.NaN;
        var sorted = new List<double>(values);
        sorted.Sort();
        int index = (int)Math.Ceiling(percentile / 100 * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }
}
