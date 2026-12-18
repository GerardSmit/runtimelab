// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

internal static partial class Concurrency
{
    [DllImport("__Internal", EntryPoint = "benchmark_row")]
    private static extern void Row(int id, int count, int checksum, int ms, int bytes, int collections, int pauseUs, int live);

    [DllImport("__Internal", EntryPoint = "smoke_report")]
    private static extern void Stage(int stage, int detail = 0);

    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
        try
        {
            Stage(1);
#if SCENES
            return Scenes();
#elif STRESS
            return Stress();
#else
            int[] counts = { 100000, 100000, 10000, 1000, 100, 10000, 1000, 12000 };
            for (int id = 0; id < counts.Length; id++)
            {
                Stage(10 + id);
                Work(id, 1);
                GC.Collect();
                long bytes = GC.GetTotalAllocatedBytes(true);
                int collections = GC.CollectionCount(0);
                long pause = GC.GetTotalPauseDuration().Ticks;
                int start = Environment.TickCount;
                int sum = Work(id, counts[id]);
                int elapsed = unchecked(Environment.TickCount - start);
                Row(id, counts[id], sum, elapsed, (int)(GC.GetTotalAllocatedBytes(true) - bytes),
                    GC.CollectionCount(0) - collections, (int)((GC.GetTotalPauseDuration().Ticks - pause) / 10),
                    (int)GC.GetTotalMemory(false));
                if (sum != counts[id] * 42) return id + 1;
            }
            return 100;
#endif
        }
        catch (Exception) { return 99; }
    }

#if !STRESS && !SCENES
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> Immediate(Task<int> ready) => await ready;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask<int> Value(ValueTask<int> ready) => await ready;

    private static async Task<int> Nested(Task<int> task, int depth)
        => depth == 1 ? await task : 1 + await Nested(task, depth - 1);

    private static async Task<int> Capture(Task<int> task, (long X, long Y, long Z) point)
        => await task + (int)(point.X + point.Y + point.Z);

    private static async Task<int> Cancel(Task<int> task)
    {
        try { return await task; }
        catch (OperationCanceledException) { return 42; }
    }

    private static async Task<int> Frames(int count)
    {
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 31) == 0) await Task.Yield();
            sum += await Value(new ValueTask<int>(42));
        }
        return sum;
    }

    private static int Work(int id, int count)
    {
        if (id == 7) return Frames(count).GetAwaiter().GetResult();
        if (id == 4)
        {
            var gate = new TaskCompletionSource<int>();
            var pending = new Task<int>[count];
            for (int i = 0; i < count; i++) pending[i] = Immediate(gate.Task);
            gate.SetResult(42);
            int total = 0;
            foreach (int value in Task.WhenAll(pending).GetAwaiter().GetResult()) total += value;
            return total;
        }
        Task<int> ready = Task.FromResult(42);
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            if (id == 0) sum += Immediate(ready).GetAwaiter().GetResult();
            else if (id == 1) sum += Value(new ValueTask<int>(42)).GetAwaiter().GetResult();
            else
            {
                var gate = new TaskCompletionSource<int>();
                Task<int> pending = id switch
                {
                    3 => Nested(gate.Task, 10),
                    5 => Capture(gate.Task, (i, -i, 1)),
                    6 => Cancel(gate.Task),
                    _ => Immediate(gate.Task)
                };
                if (pending.IsCompleted) throw new InvalidOperationException();
                if (id == 6) gate.SetCanceled();
                else gate.SetResult(id == 3 ? 33 : id == 5 ? 41 : 42);
                sum += pending.GetAwaiter().GetResult();
            }
        }
        return sum;
    }
#endif
}
