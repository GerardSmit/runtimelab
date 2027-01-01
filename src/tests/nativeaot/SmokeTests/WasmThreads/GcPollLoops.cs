// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using GcPollLoops;

// A thread must reach a GC poll within a bounded time, or a collection started
// by another thread waits for it forever. The methods that spin here neither
// allocate nor call anything else that polls, so a missing poll hangs the test
// (run it under a timeout).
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

        // These loops go back to their header only through a finally.
        Run("FinallyLoopMinOpts", arr => FinallyLoops.MinOpts(arr),
            () => Volatile.Read(ref FinallyLoops.Counter), stop => Volatile.Write(ref FinallyLoops.Stop, stop));
        Run("FinallyLoopOptimized", arr => FinallyLoops.Optimized(arr),
            () => Volatile.Read(ref FinallyLoops.Counter), stop => Volatile.Write(ref FinallyLoops.Stop, stop));
        // These loops have two entries, so they are not natural loops.
        foreach (bool enterInMiddle in new[] { false, true })
        {
            Run($"IrreducibleLoop({enterInMiddle})", arr => { IrreducibleLoops.Spin(enterInMiddle); return 0; },
                () => Volatile.Read(ref IrreducibleLoops.Counter), stop => Volatile.Write(ref IrreducibleLoops.Stop, stop));
        }

        Run(nameof(LockAtLoopEndMinOpts), LockAtLoopEndMinOpts, Progress, SetStop);
        Run(nameof(LockAtLoopEnd), LockAtLoopEnd, Progress, SetStop);
        Run(nameof(UsingAtLoopEndMinOpts), UsingAtLoopEndMinOpts, Progress, SetStop);
        Run(nameof(UsingAtLoopEnd), UsingAtLoopEnd, Progress, SetStop);

        // A loop that makes no calls and ends by itself does not poll, but none of these loops is one.
        Run(nameof(WrappedLimit), WrappedLimit, Progress, SetStop);
        Run(nameof(ZeroStep), ZeroStep, Progress, SetStop);
        Run(nameof(ZeroStepBoundsCheck), ZeroStepBoundsCheck, Progress, SetStop);
        Run(nameof(AccessOnSomeIterations), AccessOnSomeIterations, Progress, SetStop);
        Run(nameof(CallOnSomeIterations), CallOnSomeIterations, Progress, SetStop);
        Run(nameof(CallOnSomeIterationsInTry), CallOnSomeIterationsInTry, Progress, SetStop);
        Run(nameof(ChunksWithoutEnd), ChunksWithoutEnd, Progress, SetStop);
        Run(nameof(ResetWithoutPoll), ResetWithoutPoll, Progress, SetStop);

        // Recursion has no back edges. Each of these calls itself twice, so it
        // runs until stopped without its depth growing, and polls only if the
        // methods that can make several calls poll on entry.
        Run(nameof(TreeRecursion), TreeRecursion, Progress, SetStop);
        Run(nameof(TreeRecursionMinOpts), TreeRecursionMinOpts, Progress, SetStop);
        Run(nameof(TreeRecursionWithRefs), TreeRecursionWithRefs, Progress, SetStop);
        Run(nameof(MutualRecursion), MutualRecursion, Progress, SetStop);
        Run(nameof(MutualRecursionInBranches), MutualRecursionInBranches, Progress, SetStop);
        Run(nameof(MutualRecursionAfterLoop), MutualRecursionAfterLoop, Progress, SetStop);
        Run(nameof(VirtualRecursion), VirtualRecursion, Progress, SetStop);
        Run(nameof(DelegateRecursion), DelegateRecursion, Progress, SetStop);

        // These loops do end by themselves, and have to visit the right elements.
        int[] values = [1, 2, 3, 4, 5, 6, 7, 8];
        Report(nameof(FindValue), FindsValue(values));
        Report(nameof(VisitWithStep), VisitsWithStep(values));
        Report(nameof(VisitEveryThird), VisitsEveryThird(values));
        Report(nameof(SumChunks), SumsChunks());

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

        Report(name, passed);
    }

    private static void Report(string name, bool passed)
    {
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

    private static int s_limit = int.MinValue + 2;

    // The limit wraps around to a value that the counter never gets past, so unlike a loop up to a length less a
    // constant, this one does not end by itself.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WrappedLimit(int[] arr)
    {
        int sum = 0;
        int limit = s_limit;
        for (int i = 0; i <= limit - 4; i += 4)
        {
            sum += arr[(i >> 2) & 7];
            s_counter++;
            if (Volatile.Read(ref s_stop) != 0)
            {
                break;
            }
        }
        return sum;
    }

    // The methods that start a test set these, so that the compiler does not know their values.
    private static int s_step;
    private static int s_start;
    private static int s_count;
    private static int s_value;
    private static bool s_call;

    private static int ZeroStep(int[] arr)
    {
        s_step = 0;
        return SumWithStep(arr);
    }

    // The loop only ends by itself if the step is not zero.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumWithStep(int[] arr)
    {
        int sum = 0;
        int step = s_step;
        for (int i = 0; (uint)i < (uint)arr.Length; i += step)
        {
            sum += arr[i];
            s_counter++;
            if (Volatile.Read(ref s_stop) != 0)
            {
                break;
            }
        }
        return sum;
    }

    private static int ZeroStepBoundsCheck(int[] arr)
    {
        s_step = 0;
        return SumWithStepBoundsCheck(arr);
    }

    // Likewise, but only the bounds check of the array would end it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumWithStepBoundsCheck(int[] arr)
    {
        int sum = 0;
        int step = s_step;
        for (int i = 0; ; i += step)
        {
            sum += arr[i];
            s_counter++;
            if (Volatile.Read(ref s_stop) != 0)
            {
                break;
            }
        }
        return sum;
    }

    private static int AccessOnSomeIterations(int[] arr)
    {
        s_count = arr.Length;
        return SumFirst(arr);
    }

    // A loop that moves through memory on every iteration would fault in the end, but this one stops reading.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumFirst(int[] arr)
    {
        int sum = 0;
        long count = s_count;
        ref int first = ref MemoryMarshal.GetArrayDataReference(arr);
        for (long i = 0; ; i++)
        {
            if (i < count)
            {
                sum += Unsafe.Add(ref first, (nint)i);
            }
            s_counter++;
            if (Volatile.Read(ref s_stop) != 0)
            {
                break;
            }
        }
        return sum;
    }

    private static int CallOnSomeIterations(int[] arr)
    {
        s_count = int.MaxValue;
        return CallOnOddIterations(arr);
    }

    // The loop ends by itself, but its calls take far too long for a collection to wait for that.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallOnOddIterations(int[] arr)
    {
        int sum = 0;
        int count = s_count;
        for (int i = 0; i < count; i++)
        {
            if ((i & 1) != 0)
            {
                sum += SumManyTimes(arr);
            }
            s_counter++;
            if (Volatile.Read(ref s_stop) != 0)
            {
                break;
            }
        }
        return sum;
    }

    private static int ChunksWithoutEnd(int[] arr)
    {
        s_count = arr.Length;
        return SumChunksWithoutEnd(arr);
    }

    // The rows of a chunk count up to a limit, but there is always another chunk after an empty one.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumChunksWithoutEnd(int[] arr)
    {
        int sum = 0;
        int count = 0;
        int row = 0;
        int chunk = 0;
        int rowsInChunk = s_count;
        while (true)
        {
            if (++row >= count)
            {
                do
                {
                    count = (++chunk & 1) != 0 ? 0 : rowsInChunk;
                }
                while (count == 0);
                row = 0;
            }
            sum += arr[row];
            s_counter++;
            if (Volatile.Read(ref s_stop) != 0)
            {
                break;
            }
        }
        return sum;
    }

    private static int ResetWithoutPoll(int[] arr)
    {
        s_count = arr.Length;
        return SumWithReset(arr);
    }

    // The counter never gets past its limit, and the call is on another path than the one that resets the counter.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumWithReset(int[] arr)
    {
        int sum = 0;
        int count = s_count;
        int row = 0;
        while (true)
        {
            if (++row >= count)
            {
                row = 0;
            }
            else if (s_stop == 2)
            {
                sum += SumManyTimes(arr);
            }
            sum += row;
            s_counter++;
            if (Volatile.Read(ref s_stop) != 0)
            {
                break;
            }
        }
        return sum;
    }

    // Like the query of an entity component system: a ref struct that goes through the rows of several chunks.
    private ref struct Rows
    {
        private readonly ReadOnlySpan<int[]> _chunks;
        private int _chunk;
        private int _row;
        private int _count;
        private ref int _current;

        public Rows(ReadOnlySpan<int[]> chunks) => _chunks = chunks;

        public readonly Rows GetEnumerator() => this;

        public readonly ref int Current => ref _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (++_row < _count)
            {
                _current = ref Unsafe.Add(ref _current, 1);
                return true;
            }
            while (_chunk < _chunks.Length)
            {
                int[] chunk = _chunks[_chunk++];
                if (chunk.Length != 0)
                {
                    _current = ref chunk[0];
                    _row = 0;
                    _count = chunk.Length;
                    return true;
                }
            }
            return false;
        }
    }

    // The loop has the only reference to the chunks, while another thread moves objects and reuses the memory of freed ones.
    private static bool SumsChunks()
    {
        bool passed = true;
        s_stop = 0;
        s_counter = 0;
        var collector = new Thread(() =>
        {
            // Collect once for each call of SumChunks, at a different moment each time. A thread that collects without
            // waiting for the others starves them: they can find the next collection each time they wake up.
            int calls = 0;
            while (Volatile.Read(ref s_stop) == 0)
            {
                if (Progress() == calls)
                {
                    Thread.Yield();
                    continue;
                }
                calls = Progress();
                Thread.SpinWait(calls * 37 % 400);
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                for (int i = 0; i < 16; i++)
                {
                    int[] other = new int[(i % 2 + 1) * 5000];
                    other.AsSpan().Fill(1000);
                    GC.KeepAlive(other);
                }
            }
        });
        collector.Start();
        for (int i = 0; (i < 2000) && passed; i++)
        {
            passed = SumChunks(MakeChunks()) == 5000L * (1 + 4 + 7 + 2 * (2 + 5 + 8));
        }
        s_stop = 1;
        collector.Join();
        return passed;
    }

    // Not a part of the caller, which would keep the chunks alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int[][] MakeChunks()
    {
        int[][] chunks = new int[10][];
        for (int i = 0; i < chunks.Length; i++)
        {
            chunks[i] = new int[i % 3 * 5000];
            chunks[i].AsSpan().Fill(i);
        }
        Volatile.Write(ref s_counter, s_counter + 1);
        return chunks;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SumChunks(int[][] chunks)
    {
        long sum = 0;
        foreach (ref int value in new Rows(chunks))
        {
            sum += value;
            value = -1;
        }
        return sum;
    }

    private static int CallOnSomeIterationsInTry(int[] arr)
    {
        s_count = int.MaxValue;
        return CallOnOddIterationsInTry(arr);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallOnOddIterationsInTry(int[] arr)
    {
        int sum = 0;
        int count = s_count;
        try
        {
            for (int i = 0; i < count; i++)
            {
                if ((i & 1) != 0)
                {
                    sum += SumManyTimes(arr);
                }
                s_counter++;
                if (Volatile.Read(ref s_stop) != 0)
                {
                    break;
                }
            }
        }
        finally
        {
            s_counter++;
        }
        return sum;
    }

    // Ends soon enough to not poll.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumManyTimes(int[] arr)
    {
        int sum = 0;
        for (int i = 0; i < 400; i++)
        {
            sum = (sum * 31) + arr[i & 7];
        }
        return sum;
    }

    private static bool FindsValue(int[] arr)
    {
        s_value = 6;
        if (FindValue(arr) != 5)
        {
            return false;
        }

        s_value = 9;
        try
        {
            FindValue(arr);
            return false;
        }
        catch (IndexOutOfRangeException)
        {
            return true;
        }
    }

    // Only the bounds check of the array ends the search for a value that is not there.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FindValue(int[] arr)
    {
        int value = s_value;
        int i = 0;
        while (arr[i] != value)
        {
            i++;
        }
        return i;
    }

    private static bool VisitsWithStep(int[] arr)
    {
        s_start = 0;
        s_step = 3;
        if (VisitWithStep(arr) != 147)
        {
            return false;
        }

        s_start = 7;
        s_step = -3;
        return VisitWithStep(arr) == 852;
    }

    // Returns the visited elements as the digits of a number.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int VisitWithStep(int[] arr)
    {
        int visited = 0;
        int step = s_step;
        for (int i = s_start; (uint)i < (uint)arr.Length; i += step)
        {
            visited = (visited * 10) + arr[i];
        }
        return visited;
    }

    private static bool VisitsEveryThird(int[] arr)
    {
        s_start = 1;
        return VisitEveryThird(arr) == 258;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int VisitEveryThird(int[] arr)
    {
        int visited = 0;
        for (int i = s_start; (uint)i < (uint)arr.Length; i += 3)
        {
            visited = (visited * 10) + arr[i];
        }
        return visited;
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

    private static int MutualRecursionInBranches(int[] arr)
    {
        s_call = true;
        PingInBranches(RecursionDepth);
        return 0;
    }

    // The calls are in different blocks, but one path makes both.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PingInBranches(int depth)
    {
        if (depth == 0 || Volatile.Read(ref s_stop) != 0)
        {
            return;
        }

        if (s_call)
        {
            PongInBranches(depth - 1);
        }
        s_counter++;
        if (s_call)
        {
            PongInBranches(depth - 1);
        }
        s_counter++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PongInBranches(int depth)
    {
        PingInBranches(depth);
        s_counter++;
    }

    private static int MutualRecursionAfterLoop(int[] arr)
    {
        s_count = 1;
        PingAfterLoop(RecursionDepth);
        return 0;
    }

    // The loop makes one call and ends before it gets to its back edge, where it would poll.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PingAfterLoop(int depth)
    {
        if (depth == 0 || Volatile.Read(ref s_stop) != 0)
        {
            return;
        }

        for (int i = 1; ; i++)
        {
            PongAfterLoop(depth - 1);
            if (i >= s_count)
            {
                break;
            }
            s_counter++;
        }
        PongAfterLoop(depth - 1);
        s_counter++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PongAfterLoop(int depth)
    {
        PingAfterLoop(depth);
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
