// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if STRESS
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

internal static partial class Concurrency
{
    [DllImport("__Internal", EntryPoint = "benchmark_cpu")]
    private static extern int Cpu();

    [DllImport("__Internal", EntryPoint = "benchmark_pin")]
    private static extern int Pin(int cpu);

    private static int s_count, s_mask, s_error, s_ready, s_start;
    private static readonly object s_lock = new();
    private static int s_locked;
    private static long s_wide;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int depth, byte[] root)
    {
        if (depth == 0)
        {
            GC.Collect();
            throw new InvalidOperationException();
        }
        try { return 1 + Recurse(depth - 1, root); }
        catch (InvalidOperationException) when (depth == 1) { return root[0]; }
    }

    private static void Worker(int index)
    {
        try
        {
            if (Pin(index % Environment.ProcessorCount) != 0) s_error = 3;
            var root = new byte[] { 42 };
            Interlocked.Increment(ref s_ready);
            while (Volatile.Read(ref s_start) == 0) Thread.Sleep(1);
            for (int i = 0; i < 25000; i++)
            {
                Interlocked.Increment(ref s_count);
                Interlocked.Increment(ref s_wide);
                if ((i & 255) == 0)
                {
                    Interlocked.Or(ref s_mask, 1 << Cpu());
                    var data = new byte[128];
                    data[0] = (byte)i;
                    lock (s_lock) s_locked++;
                    if ((i & 4095) == 0 && Recurse(12, root) != 53) s_error = 1;
                    GC.KeepAlive(data);
                    Thread.Sleep(1);
                }
            }
        }
        catch (Exception) { s_error = 2; }
    }

    private static async Task<int> NestedWork()
    {
        int value = await Task.Run(async () => await Task.Run(() => 21));
        await Task.Delay(1);
        return value * 2;
    }

    private static int Stress()
    {
        int start = Environment.TickCount;
        int gc = GC.CollectionCount(0);
        int before = (int)GC.GetTotalMemory(true);
        Stage(2);
        var threads = new Thread[4];
        for (int i = 0; i < threads.Length; i++)
        {
            int index = i;
            threads[i] = new Thread(() => Worker(index));
            threads[i].Start();
        }
        while (Volatile.Read(ref s_ready) < threads.Length && unchecked(Environment.TickCount - start) < 10000)
            Thread.Sleep(1);
        Stage(3);
        Volatile.Write(ref s_start, 1);
        foreach (var t in threads)
            if (!t.Join(120000))
            {
                Row(0, s_ready, s_mask, unchecked(Environment.TickCount - start), s_count, s_error, s_locked, 0);
                return 10;
            }
        Row(0, Environment.ProcessorCount, s_mask, unchecked(Environment.TickCount - start), s_count,
            GC.CollectionCount(0) - gc, s_locked, (int)GC.GetTotalMemory(true) - before);
        if (s_error != 0 || s_count != 100000 || s_wide != s_count || s_locked != 392 || s_mask == 0) return 11;
        Stage(4);
        for (int i = 0; i < 32; i++)
        {
            var t = new Thread(() => Interlocked.Increment(ref s_count));
            t.Start();
            if (!t.Join(5000)) return 12;
        }
        Stage(5);
        Task<int>[] jobs = { NestedWork(), NestedWork() };
        var first = Task.WhenAny(jobs);
        var all = Task.WhenAll(jobs);
        if (!all.Wait(15000)) return 13;
        if (!first.Wait(5000) || first.Result.Result != 42 ||
            all.Result[0] + all.Result[1] != 84 || s_count != 100032) return 14;
        Row(1, 32, s_count, unchecked(Environment.TickCount - start), 0, GC.CollectionCount(0) - gc,
            0, (int)GC.GetTotalMemory(true) - before);
        return 100;
    }
}
#endif
