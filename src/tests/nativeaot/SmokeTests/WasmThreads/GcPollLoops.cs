// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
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

        // Recursion has no back edges. Each of these calls itself twice, so it
        // runs until stopped without its depth growing, and polls only if the
        // methods that can make several calls poll on entry.
        Run(nameof(TreeRecursion), TreeRecursion, Progress, SetStop);
        Run(nameof(TreeRecursionMinOpts), TreeRecursionMinOpts, Progress, SetStop);
        Run(nameof(TreeRecursionWithRefs), TreeRecursionWithRefs, Progress, SetStop);
        Run(nameof(MutualRecursion), MutualRecursion, Progress, SetStop);
        Run(nameof(VirtualRecursion), VirtualRecursion, Progress, SetStop);
        Run(nameof(DelegateRecursion), DelegateRecursion, Progress, SetStop);

        // Counted loops with a limit the compiler cannot bound, such as the vector loops of span helpers, poll once per
        // chunk of iterations. A collection must not wait for the rest of such a loop.
        RunLatency(nameof(UIntCounted), UIntCounted);
        RunLatency(nameof(NuintCounted), NuintCounted);
        RunLatency(nameof(NuintCountedDown), NuintCountedDown);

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

    // Runs "loop" on another thread, which stays in it for a few hundred milliseconds without a call. A collection
    // that starts meanwhile has to complete long before the loop ends.
    private static void RunLatency(string name, Func<int[], int> loop)
    {
        bool passed;
        try
        {
            Volatile.Write(ref s_started, 0);
            int[] arr = [1, 2, 3, 4, 5, 6, 7, 8];
            long loopMs = 0;
            var spinner = new Thread(() =>
            {
                long begin = Stopwatch.GetTimestamp();
                loop(arr);
                loopMs = (long)Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            });
            spinner.Start();
            while (Volatile.Read(ref s_started) == 0)
            {
                Thread.Sleep(1);
            }
            Thread.Sleep(20);

            long worst = 0;
            for (int i = 0; i < 3; i++)
            {
                long start = Stopwatch.GetTimestamp();
                GC.Collect();
                worst = Math.Max(worst, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            spinner.Join();
            // A loop that ends before the collections have run would pass without testing anything.
            passed = (worst < 100) && (loopMs > 200);
            Console.WriteLine($"{name}: slowest collection {worst} ms, loop {loopMs} ms");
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

    private static int s_started;

    // About 2^28 to 2^29 iterations on a 32-bit and a 64-bit target.
    private static nuint Limit => (nuint)(IntPtr.Size == 8 ? 8_000_000_000L : 0xF000_0000L);

    // Mixing the sum keeps the compiler from computing the loop in closed form. The counters of these loops go
    // up (or down) by a constant to a limit that does not change.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int UIntCounted(int[] arr)
    {
        int sum = 0;
        Volatile.Write(ref s_started, 1);
        for (uint i = 0; i < 0x5000_0000u; i += 3)
        {
            sum = sum * 31 + arr[(int)(i & 7)];
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int NuintCounted(int[] arr)
    {
        int sum = 0;
        Volatile.Write(ref s_started, 1);
        for (nuint i = 0; i < Limit; i += 16)
        {
            sum = sum * 31 + arr[(int)(i & 7)];
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int NuintCountedDown(int[] arr)
    {
        int sum = 0;
        Volatile.Write(ref s_started, 1);
        for (nuint i = Limit; i > 0x40; i -= 16)
        {
            sum = sum * 31 + arr[(int)(i & 7)];
        }
        return sum;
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

    // Deep enough to never finish: 2^48 leaves.
    private const int RecursionDepth = 48;

    private static int TreeRecursion(int[] arr)
    {
        Tree(RecursionDepth);
        return 0;
    }

    // Updating the counter after the calls keeps them from being tail calls.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Tree(int depth)
    {
        if (depth == 0 || Volatile.Read(ref s_stop) != 0)
        {
            return;
        }

        Tree(depth - 1);
        Tree(depth - 1);
        s_counter++;
    }

    private static int TreeRecursionMinOpts(int[] arr)
    {
        TreeMinOpts(RecursionDepth);
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static void TreeMinOpts(int depth)
    {
        if (depth == 0 || Volatile.Read(ref s_stop) != 0)
        {
            return;
        }

        TreeMinOpts(depth - 1);
        TreeMinOpts(depth - 1);
        s_counter++;
    }

    private static int TreeRecursionWithRefs(int[] arr) => TreeWithRefs(arr, RecursionDepth);

    // The array stays live across both calls, so the GC must find it on the shadow stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int TreeWithRefs(int[] arr, int depth)
    {
        if (depth == 0 || Volatile.Read(ref s_stop) != 0)
        {
            return arr[depth & 7];
        }

        int sum = TreeWithRefs(arr, depth - 1);
        sum += TreeWithRefs(arr, depth - 1);
        s_counter++;
        return sum + arr[depth & 7];
    }

    private static int MutualRecursion(int[] arr)
    {
        Ping(RecursionDepth);
        return 0;
    }

    // Each calls the other once, so neither method calls itself.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Ping(int depth)
    {
        if (depth == 0 || Volatile.Read(ref s_stop) != 0)
        {
            return;
        }

        Pong(depth - 1);
        Pong(depth - 1);
        s_counter++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Pong(int depth)
    {
        Ping(depth);
        s_counter++;
    }

    private interface IVisitor
    {
        void Visit(int depth);
    }

    private sealed class Left : IVisitor
    {
        public IVisitor Next;

        public void Visit(int depth)
        {
            if (depth == 0 || Volatile.Read(ref s_stop) != 0)
            {
                return;
            }

            Next.Visit(depth - 1);
            Next.Visit(depth - 1);
            s_counter++;
        }
    }

    private sealed class Right : IVisitor
    {
        public IVisitor Next;

        public void Visit(int depth)
        {
            Next.Visit(depth);
            s_counter++;
        }
    }

    private static int VirtualRecursion(int[] arr)
    {
        var left = new Left();
        var right = new Right { Next = left };
        left.Next = right;
        ((IVisitor)left).Visit(RecursionDepth);
        return 0;
    }

    private static Action<int> s_delegate;

    private static int DelegateRecursion(int[] arr)
    {
        s_delegate = depth =>
        {
            if (depth == 0 || Volatile.Read(ref s_stop) != 0)
            {
                return;
            }

            s_delegate(depth - 1);
            s_delegate(depth - 1);
            s_counter++;
        };
        s_delegate(RecursionDepth);
        return 0;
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
