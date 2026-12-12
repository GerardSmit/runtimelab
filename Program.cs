// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

internal static class Program
{
    [DllImport("*", EntryPoint = "WasmGCFrame")]
    private static extern int WasmGCFrame(int budgetMicroseconds);

    private sealed class Actor(int id)
    {
        public readonly int Id = id;
        public int X = id * 37 & 1023;
        public int Y = id * 53 & 1023;
        public int Vx = 1 + id % 5;
        public int Vy = 1 + id % 7;
        public Sprite? Target;
    }

    private sealed class Sprite(Actor owner, int frame)
    {
        public readonly Actor Owner = owner;
        public readonly int Frame = frame;
        public readonly int X = owner.X;
        public readonly int Y = owner.Y;
    }

    // One fixed simulation step. Render commands normally die at the end of the frame.
    // Actors retarget in staggered groups and keep another actor's snapshot for 16 frames.
    private static uint Update(Actor[] actors, int frame, uint hash)
    {
        var commands = new Sprite[actors.Length];
        for (int i = 0; i < actors.Length; i++)
        {
            Actor actor = actors[i];
            if ((uint)(actor.X + actor.Vx) >= 1024)
                actor.Vx = -actor.Vx;
            if ((uint)(actor.Y + actor.Vy) >= 1024)
                actor.Vy = -actor.Vy;
            actor.X += actor.Vx;
            actor.Y += actor.Vy;
            commands[i] = new Sprite(actor, frame);
        }

        for (int i = frame & 15; i < actors.Length; i += 16)
        {
            actors[i].Target = commands[TargetIndex(i, frame, actors.Length)];
        }

        foreach (Sprite sprite in commands)
        {
            Sprite target = sprite.Owner.Target ?? sprite;
            int dx = sprite.X - target.X;
            int dy = sprite.Y - target.Y;
            hash = unchecked(hash * 16777619u ^ (uint)(dx * dx + dy * dy));
        }
        return hash;
    }

    private static int TargetIndex(int i, int frame, int count) => (i + 1 + frame / 16) % count;

    private static void Validate(Actor[] actors, int frame)
    {
        for (int i = 0; i < actors.Length; i++)
        {
            int captured = frame - ((frame - i) & 15);
            Sprite? target = actors[i].Target;
            if (actors[i].Id != i || (captured < 0 ? target != null :
                target == null || target.Frame != captured || target.Owner != actors[TargetIndex(i, captured, actors.Length)]))
            {
                throw new InvalidOperationException($"Broken target on actor {i} after frame {frame}.");
            }
        }
    }

    private static double Microseconds(long ticks) => ticks * 1_000_000.0 / Stopwatch.Frequency;

    // Nearest rank in the sorted prefix. Batch has no active slices.
    private static double Percentile(long[] ticks, int count, int perMille) =>
        count == 0 ? 0 : Microseconds(ticks[(int)((count * (long)perMille - 1) / 1000)]);

    private static void Main(string[] args)
    {
        int count = args.Length > 0 ? int.Parse(args[0]) : 2_000;
        int frames = args.Length > 1 ? int.Parse(args[1]) : 6_000;
        int warmup = args.Length > 2 ? int.Parse(args[2]) : 1_000;
        int budget = args.Length > 3 ? int.Parse(args[3]) : 500;
        if (count < 1 || frames < 1 || warmup < 0 || warmup > int.MaxValue - frames || budget < 1 || args.Length > 4)
            throw new ArgumentException("Expected actors, timed frames, warmup frames and budget in microseconds.");

        GCLatencyMode mode = GCSettings.LatencyMode;
        bool workstation = Environment.GetEnvironmentVariable("DOTNET_GCWasmMarkSweep") == "0";
        bool selected = GC.GetConfigurationVariables().TryGetValue("WasmMarkSweep", out object? active) && active is true;
        if (selected == workstation || (selected && mode is not (GCLatencyMode.Batch or GCLatencyMode.LowLatency)))
        {
            throw new InvalidOperationException("Expected Workstation or the Wasm collector in Batch or LowLatency.");
        }

        var elapsed = new long[frames];
        var slices = new long[frames];
        var actors = new Actor[count];
        for (int i = 0; i < count; i++)
            actors[i] = new Actor(i);

        uint hash = 2166136261;
        for (int i = 0; i < warmup; i++)
        {
            hash = Update(actors, i, hash);
            WasmGCFrame(budget);
        }
        Validate(actors, warmup - 1);

        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);
        TimeSpan pause = GC.GetTotalPauseDuration();
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        int work = 0, completed = 0, overBudget = 0, missed60 = 0;
        long total = 0;
        for (int i = 0; i < frames; i++)
        {
            long start = Stopwatch.GetTimestamp();
            hash = Update(actors, warmup + i, hash);
            long before = Stopwatch.GetTimestamp();
            int status = WasmGCFrame(budget);
            long end = Stopwatch.GetTimestamp();

            elapsed[i] = end - start;
            total += elapsed[i];
            if (elapsed[i] * 60 > Stopwatch.Frequency)
                missed60++;
            if (status != 0)
            {
                if (workstation || mode == GCLatencyMode.Batch || status is not (1 or 2))
                    throw new InvalidOperationException($"Unexpected frame status {status} in {mode}.");
                slices[work++] = end - before;
                if (status == 2)
                    completed++;
                if (Microseconds(end - before) > budget)
                    overBudget++;
            }
        }

        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        pause = GC.GetTotalPauseDuration() - pause;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;
        GCMemoryInfo info = GC.GetGCMemoryInfo();

        // Check the final old-to-young edges across a forced collection outside the measurements.
        GC.Collect();
        Validate(actors, warmup + frames - 1);
        Array.Sort(elapsed);
        Array.Sort(slices, 0, work);
        string name = workstation ? "Workstation" : mode.ToString();
        Console.WriteLine($"RESULT mode={name} actors={count} frames={frames} warmup={warmup} budgetUs={budget} checksum={hash:X8} " +
            $"meanUs={Microseconds(total) / frames:F3} p50Us={Percentile(elapsed, frames, 500):F3} " +
            $"p99Us={Percentile(elapsed, frames, 990):F3} p999Us={Percentile(elapsed, frames, 999):F3} " +
            $"maxUs={Microseconds(elapsed[^1]):F3} missed60={missed60} " +
            $"slices={work} completed={completed} overBudget={overBudget} " +
            $"sliceP99Us={Percentile(slices, work, 990):F3} sliceMaxUs={Percentile(slices, work, 1000):F3} " +
            $"gc0={gen0} gc1={gen1} gc2={gen2} pauseMs={pause.TotalMilliseconds:F3} " +
            $"allocatedBytes={allocated} committedBytes={info.TotalCommittedBytes} linearBytes={info.MemoryLoadBytes}");
    }
}
