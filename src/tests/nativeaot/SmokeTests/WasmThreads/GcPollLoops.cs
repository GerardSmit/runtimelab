// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using GcPollLoops;

// A thread spinning in a loop must reach a GC poll on every iteration, or a
// collection started by another thread waits for it forever. These loops go
// back to their header only through a finally and neither allocate nor call
// anything that polls, so a missing poll hangs the test (run it under a timeout).
public static class Program
{
    private static int s_failed;

    public static int Main()
    {
        // NAOT-LLVM: exercise explicit tail calls on native targets with musttail support.
        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is
            System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.Arm64)
        {
            if (TailCalls.Direct(1_000_000) != 42)
                return 1;
            Console.WriteLine("Tail calls passed");
        }

        Run("FinallyLoopMinOpts", arr => FinallyLoops.MinOpts(arr),
            () => Volatile.Read(ref FinallyLoops.Counter), stop => Volatile.Write(ref FinallyLoops.Stop, stop));
        Run("FinallyLoopOptimized", arr => FinallyLoops.Optimized(arr),
            () => Volatile.Read(ref FinallyLoops.Counter), stop => Volatile.Write(ref FinallyLoops.Stop, stop));
        Run(nameof(LockAtLoopEndMinOpts), LockAtLoopEndMinOpts, Progress, SetStop);
        Run(nameof(LockAtLoopEnd), LockAtLoopEnd, Progress, SetStop);
        Run(nameof(UsingAtLoopEndMinOpts), UsingAtLoopEndMinOpts, Progress, SetStop);
        Run(nameof(UsingAtLoopEnd), UsingAtLoopEnd, Progress, SetStop);

        Console.WriteLine(s_failed == 0 ? "All passed" : $"{s_failed} failed");
        return s_failed == 0 ? 100 : 1;
    }

    // Runs "loop" on another thread, collects while it spins, then stops it.
    private static void Run(string name, Func<int[], int> loop, Func<int> progress, Action<int> setStop)
    {
        bool passed;
        try
        {
            setStop(0);
            int[] arr = [1, 2, 3, 4, 5, 6, 7, 8];
            var spinner = new Thread(() => loop(arr));
            spinner.Start();

            // Make sure the spinner is in the loop before collecting.
            int start = progress();
            while (progress() == start)
            {
                Thread.Sleep(1);
            }

            for (int i = 0; i < 5; i++)
            {
                GC.Collect();
            }

            setStop(1);
            spinner.Join();
            passed = !spinner.IsAlive;
        }
        catch (Exception e)
        {
            Console.WriteLine($"{name}: exception: {e}");
            passed = false;
        }

        Console.WriteLine($"{name}: {(passed ? "Ok" : "FAILED")}");
        if (!passed)
        {
            s_failed++;
        }
    }

    private static int s_stop;
    private static int s_counter;
    private static readonly object s_lock = new object();

    private static int Progress() => Volatile.Read(ref s_counter);

    private static void SetStop(int stop) => Volatile.Write(ref s_stop, stop);

    private struct Scope : IDisposable
    {
        public void Dispose() => s_counter++;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int LockAtLoopEndMinOpts(int[] arr)
    {
        int sum = 0;
        int i = 0;
        while (Volatile.Read(ref s_stop) == 0)
        {
            lock (s_lock)
            {
                sum += arr[i++ & 7];
                s_counter++;
            }
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LockAtLoopEnd(int[] arr)
    {
        int sum = 0;
        int i = 0;
        while (Volatile.Read(ref s_stop) == 0)
        {
            lock (s_lock)
            {
                sum += arr[i++ & 7];
                s_counter++;
            }
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int UsingAtLoopEndMinOpts(int[] arr)
    {
        int sum = 0;
        int i = 0;
        while (Volatile.Read(ref s_stop) == 0)
        {
            using (new Scope())
            {
                sum += arr[i++ & 7];
            }
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int UsingAtLoopEnd(int[] arr)
    {
        int sum = 0;
        int i = 0;
        while (Volatile.Read(ref s_stop) == 0)
        {
            using (new Scope())
            {
                sum += arr[i++ & 7];
            }
        }
        return sum;
    }
}
