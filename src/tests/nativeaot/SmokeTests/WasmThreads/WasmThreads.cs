// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using System.Threading.Tasks;

// Managed threads on native LLVM and threaded WebAssembly builds.
public static partial class Program
{
    private static int s_failed;

    public static int Main()
    {
        // First, while the thread pool has not started any workers.
        Run(nameof(ProcessorCountOnWasi), ProcessorCountOnWasi);
        Run(nameof(UnboxingStubLookupsOnFirstUse), UnboxingStubLookupsOnFirstUse);
        Run(nameof(StartAndJoin), StartAndJoin);
        Run(nameof(ThreadStaticsArePerThread), ThreadStaticsArePerThread);
        Run(nameof(InterlockedAcrossThreads), InterlockedAcrossThreads);
        Run(nameof(LockAcrossThreads), LockAcrossThreads);
        Run(nameof(VolatileHandshake), VolatileHandshake);
        Run(nameof(PublishObjectAcrossThreads), PublishObjectAcrossThreads);
        Run(nameof(MonitorWaitPulse), MonitorWaitPulse);
        Run(nameof(GCWhileOtherThreadsAllocate), GCWhileOtherThreadsAllocate);
        Run(nameof(OldToYoungReferences), OldToYoungReferences);
        Run(nameof(BackgroundGCWhileOtherThreadsWrite), BackgroundGCWhileOtherThreadsWrite);
        Run(nameof(GCWhileOtherThreadSpins), GCWhileOtherThreadSpins);
        Run(nameof(WorkWhileOtherThreadCollects), WorkWhileOtherThreadCollects);
        Run(nameof(FinalizerThread), FinalizerThread);
        Run(nameof(ThreadPoolTasks), ThreadPoolTasks);
        Run(nameof(ManyThreadsWhileMainWaits), ManyThreadsWhileMainWaits);
        Run(nameof(ThreadPoolGrowsWhileMainWaits), ThreadPoolGrowsWhileMainWaits);
        Run(nameof(WarnOnBlockingWait), WarnOnBlockingWait);
        Run(nameof(StackLimitsOnOtherThreads), StackLimitsOnOtherThreads);
        Run(nameof(EnterCooperativeModeWhileCompacting), EnterCooperativeModeWhileCompacting);
        Run(nameof(MemoryBarrierOrdersStoreAndLoad), MemoryBarrierOrdersStoreAndLoad);
        Run(nameof(VolatileFieldsOfPackedStructs), VolatileFieldsOfPackedStructs);
        Run(nameof(VolatileFieldOfPackedLocal), VolatileFieldOfPackedLocal);
        Run(nameof(VolatileBlockOperations), VolatileBlockOperations);
        Run(nameof(DispatchWhileCellsChange), DispatchWhileCellsChange);

        Console.WriteLine(s_failed == 0 ? "All passed" : $"{s_failed} failed");
        return s_failed == 0 ? 100 : 1;
    }

    private static void Run(string name, Func<bool> test)
    {
        bool passed;
        try
        {
            passed = test();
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

    private static bool StartAndJoin()
    {
        int mainThreadId = Environment.CurrentManagedThreadId;
        int otherThreadId = 0;
        bool ran = false;
        var thread = new Thread(() =>
        {
            otherThreadId = Environment.CurrentManagedThreadId;
            ran = true;
        });
        thread.Start();
        thread.Join();
        return ran && otherThreadId != 0 && otherThreadId != mainThreadId && !thread.IsAlive;
    }

    [ThreadStatic]
    private static int t_value;

    [ThreadStatic]
    private static object t_object;

    private static bool ThreadStaticsArePerThread()
    {
        t_value = 42;
        t_object = "main";

        int otherBefore = -1;
        object otherObjectBefore = "unset";
        var thread = new Thread(() =>
        {
            otherBefore = t_value;
            otherObjectBefore = t_object;
            t_value = 7;
            t_object = "other";
        });
        thread.Start();
        thread.Join();

        return otherBefore == 0 && otherObjectBefore == null && t_value == 42 && (string)t_object == "main";
    }

    private static Thread[] StartThreads(int count, Action<int> body)
    {
        var threads = new Thread[count];
        for (int i = 0; i < count; i++)
        {
            int index = i;
            threads[i] = new Thread(() => body(index));
            threads[i].Start();
        }
        return threads;
    }

    private static void JoinAll(Thread[] threads)
    {
        foreach (Thread thread in threads)
        {
            thread.Join();
        }
    }

    private static bool InterlockedAcrossThreads()
    {
        const int Iterations = 100_000;
        int counter = 0;
        long longCounter = 0;
        JoinAll(StartThreads(4, _ =>
        {
            for (int i = 0; i < Iterations; i++)
            {
                Interlocked.Increment(ref counter);
                Interlocked.Add(ref longCounter, 2);
            }
        }));
        return counter == 4 * Iterations && longCounter == 8L * Iterations;
    }

    private static bool LockAcrossThreads()
    {
        const int Iterations = 50_000;
        var gate = new object();
        var newLock = new Lock();
        long plain = 0;
        long plain2 = 0;
        JoinAll(StartThreads(4, _ =>
        {
            for (int i = 0; i < Iterations; i++)
            {
                lock (gate)
                {
                    plain++;
                }
                lock (newLock)
                {
                    plain2 += 3;
                }
            }
        }));
        return plain == 4 * Iterations && plain2 == 12L * Iterations;
    }

    private static volatile int s_flag;
    private static int s_payload;

    private static bool VolatileHandshake()
    {
        const int Rounds = 10_000;
        bool ok = true;
        var producer = new Thread(() =>
        {
            for (int i = 1; i <= Rounds; i++)
            {
                while (s_flag != 0)
                {
                }
                s_payload = i;
                s_flag = 1;
            }
        });
        producer.Start();
        for (int i = 1; i <= Rounds; i++)
        {
            while (s_flag != 1)
            {
            }
            if (s_payload != i)
            {
                ok = false;
            }
            s_flag = 0;
        }
        producer.Join();
        return ok;
    }

    private sealed class Published
    {
        public int Value;
        public int Twice;
        public string Text;

        public Published(int value)
        {
            Value = value;
            Twice = value * 2;
            Text = "published";
        }
    }

    private static Published s_published;

    // An object stored to a heap field without any other synchronization must be fully
    // initialized for any thread that reads the reference: on weakly ordered targets the
    // GC write barrier publishes it with a release store.
    private static bool PublishObjectAcrossThreads()
    {
        const int Rounds = 100_000;
        int failures = 0;
        s_published = null;
        var producer = new Thread(() =>
        {
            for (int i = 1; i <= Rounds; i++)
            {
                s_published = new Published(i);
            }
        });
        producer.Start();
        int seen = 0;
        while (seen < Rounds)
        {
            // The acquire keeps the load in the loop; the writer has no fence of its own.
            Published published = Volatile.Read(ref s_published);
            if (published != null && published.Value != seen)
            {
                if (published.Twice != published.Value * 2 || published.Text?.Length != 9)
                {
                    failures++;
                }
                seen = published.Value;
            }
        }
        producer.Join();
        return failures == 0;
    }

    private static bool MonitorWaitPulse()
    {
        var gate = new object();
        var queue = new Queue<int>();
        const int Count = 1000;
        long sum = 0;
        var consumer = new Thread(() =>
        {
            for (int received = 0; received < Count; received++)
            {
                int item;
                lock (gate)
                {
                    while (queue.Count == 0)
                    {
                        Monitor.Wait(gate);
                    }
                    item = queue.Dequeue();
                }
                sum += item;
            }
        });
        consumer.Start();
        for (int i = 1; i <= Count; i++)
        {
            lock (gate)
            {
                queue.Enqueue(i);
                Monitor.Pulse(gate);
            }
        }
        consumer.Join();
        return sum == (long)Count * (Count + 1) / 2;
    }

    private sealed class Node
    {
        public Node Next;
        public int Value;
        public byte[] Payload;
    }

    // Each thread builds and checks linked lists while the GC runs: the lists only survive if
    // every thread's shadow stack is reported.
    private static bool GCWhileOtherThreadsAllocate()
    {
        const int Lists = 200;
        const int Length = 500;
        int failures = 0;
        bool stop = false;
        var collector = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                GC.Collect();
                Thread.Sleep(1);
            }
        });
        collector.Start();

        JoinAll(StartThreads(4, index =>
        {
            for (int list = 0; list < Lists; list++)
            {
                Node head = null;
                for (int i = 0; i < Length; i++)
                {
                    head = new Node { Next = head, Value = i + index, Payload = new byte[16 + (i % 64)] };
                }

                int expected = Length - 1;
                for (Node node = head; node != null; node = node.Next, expected--)
                {
                    if (node.Value != expected + index || node.Payload.Length != 16 + (expected % 64))
                    {
                        Interlocked.Increment(ref failures);
                        break;
                    }
                }
                if (expected != -1)
                {
                    Interlocked.Increment(ref failures);
                }
            }
        }));

        Volatile.Write(ref stop, true);
        collector.Join();
        Console.WriteLine($"  GCs during the test: {GC.CollectionCount(0)}");
        return failures == 0;
    }

    // On 64-bit native targets the array spans several 2 MB card bundles. Young objects
    // reachable only from the large array must survive ephemeral and background GCs.
    private static bool OldToYoungReferences()
    {
        object[] values = new object[1024 * 1024];
        GC.Collect();
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = i;
        }
        GC.Collect(0);
        GC.Collect();
        for (int i = 0; i < values.Length; i++)
        {
            if ((int)values[i] != i)
                return false;
        }
        return true;
    }

    // Other threads move old objects between two arrays while background GCs mark them. An object
    // moved from an array the GC has not marked yet into one it already marked only survives if
    // the write barrier records the store for the GC to revisit (write watch).
    private static bool BackgroundGCWhileOtherThreadsWrite()
    {
        // 32-bit ARM Linux has no write watch, and with that no background GC, as in the NativeAOT compiler of .NET.
        if (RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Armv6 && !OperatingSystem.IsWindows())
        {
            Console.WriteLine("  Skipped: there is no background GC");
            return true;
        }

        if (GCSettings.LatencyMode != GCLatencyMode.Interactive)
        {
            Console.WriteLine($"  Concurrent GC is off: {GCSettings.LatencyMode}");
            return false;
        }

        const int Count = 200_000;
        const int Writers = 2;
        var left = new Node[Count];
        var right = new Node[Count];
        for (int i = 0; i < Count; i++)
        {
            left[i] = new Node { Value = i, Payload = new byte[16 + (i % 64)] };
            left[i].Payload[0] = (byte)i;
        }
        GC.Collect();
        GC.Collect();

        int failures = 0;
        bool stop = false;
        Thread[] writers = StartThreads(Writers, index =>
        {
            var random = new Random(index);
            while (!Volatile.Read(ref stop))
            {
                int i = random.Next(Count / Writers) * Writers + index;
                Node[] from = left[i] != null ? left : right;
                Node[] to = from == left ? right : left;
                Node node = from[i];
                from[i] = null;
                to[i] = node;
                if (node == null || node.Value != i || node.Payload.Length != 16 + (i % 64) || node.Payload[0] != (byte)i)
                {
                    Interlocked.Increment(ref failures);
                }
            }
        });

        long backgroundGCs = 0;
        for (int gc = 0; gc < 5; gc++)
        {
            long before = GC.GetGCMemoryInfo(GCKind.Background).Index;
            GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (GC.GetGCMemoryInfo(GCKind.Background).Index == before && timeout.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(1);
            }
            if (GC.GetGCMemoryInfo(GCKind.Background).Index != before)
            {
                backgroundGCs++;
            }
        }

        Volatile.Write(ref stop, true);
        JoinAll(writers);
        GC.Collect();
        for (int i = 0; i < Count; i++)
        {
            Node node = left[i] ?? right[i];
            if ((left[i] != null && right[i] != null) || node == null || node.Value != i ||
                node.Payload.Length != 16 + (i % 64) || node.Payload[0] != (byte)i)
            {
                failures++;
            }
        }

        // Under GC stress the runtime collects at almost every safe point, and a requested background GC can be
        // skipped or run as a blocking GC, so only require that at least one ran.
        Console.WriteLine($"  Background GCs: {backgroundGCs}, lost or corrupted objects: {failures}");
        return failures == 0 && backgroundGCs > 0;
    }

    // A thread in a loop without calls or allocations must still let the GC suspend it.
    private static bool GCWhileOtherThreadSpins()
    {
        bool stop = false;
        long iterations = 0;
        var spinner = new Thread(() =>
        {
            long local = 0;
            while (!Volatile.Read(ref stop))
            {
                local++;
            }
            iterations = local;
        });
        spinner.Start();
        Thread.Sleep(10);
        for (int i = 0; i < 10; i++)
        {
            GC.Collect();
        }
        Volatile.Write(ref stop, true);
        spinner.Join();
        return iterations > 0;
    }

    private static int s_finalized;
    private static int s_finalizerThreadId;

    private sealed class Finalizable
    {
        ~Finalizable()
        {
            s_finalizerThreadId = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref s_finalized);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateFinalizables()
    {
        for (int i = 0; i < 100; i++)
        {
            new Finalizable();
        }
    }

    // The time between two collections is shorter than the time it takes to wake up after the first one. Without a turn for
    // the threads that wait, this took minutes on Linux.
    private static bool WorkWhileOtherThreadCollects()
    {
        bool stop = false;
        int collections = 0;
        var collector = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                GC.Collect();
                collections++;
            }
        });
        collector.Start();

        long start = Environment.TickCount64;
        int rounds = 0;
        bool valid = true;
        for (; rounds < 50 && valid && Environment.TickCount64 - start < 60_000; rounds++)
        {
            var arrays = new int[10][];
            for (int i = 0; i < arrays.Length; i++)
            {
                arrays[i] = new int[i % 3 * 5000];
                arrays[i].AsSpan().Fill(i);
            }
            for (int i = 0; i < arrays.Length; i++)
            {
                valid &= arrays[i].AsSpan().IndexOfAnyExcept(i) < 0;
            }
        }

        Volatile.Write(ref stop, true);
        collector.Join();
        Console.WriteLine($"  {rounds} rounds and {collections} collections in {Environment.TickCount64 - start} ms");
        return valid && rounds == 50;
    }

    private static bool FinalizerThread()
    {
        AllocateFinalizables();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return s_finalized == 100 && s_finalizerThreadId != Environment.CurrentManagedThreadId;
    }

    // A JS interop thread can ask for a warning before each blocking wait. The wait then goes ahead.
    [DynamicDependency("WarnOnBlockingWaitOnJSInteropThread", typeof(Thread))]
    private static bool WarnOnBlockingWait()
    {
        FieldInfo? warn = typeof(Thread).GetField("WarnOnBlockingWaitOnJSInteropThread", BindingFlags.Public | BindingFlags.Static);
        if (warn == null)
        {
            // Only threaded WebAssembly has it.
            return !OperatingSystem.IsBrowser() && !OperatingSystem.IsWasi();
        }

        using var signal = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            Thread.Sleep(100);
            signal.Set();
        });
        thread.Start();

        warn.SetValue(null, true);
        try
        {
            signal.Wait();
        }
        finally
        {
            warn.SetValue(null, false);
        }

        thread.Join();
        return signal.IsSet;
    }

    private static bool ThreadPoolTasks()
    {
        var tasks = new Task<int>[8];
        for (int i = 0; i < tasks.Length; i++)
        {
            int n = i;
            tasks[i] = Task.Run(() => n * n);
        }
        Task.WaitAll(tasks);
        int sum = 0;
        foreach (Task<int> task in tasks)
        {
            sum += task.Result;
        }
        return sum == 140 && Parallel.For(0, 100, _ => { }).IsCompleted;
    }

    private interface INumbered
    {
        int GetNumber();
    }

    // The code of each instantiation adds another size. There are more instantiations than the compiler compares types
    // for at a call site, so that the calls keep their dispatch cells.
    private sealed class Numbered<T>(int number) : INumbered where T : unmanaged
    {
        private readonly int _number = number;

        public int GetNumber() => _number + Unsafe.SizeOf<T>();
    }

    // Call sites that see all the types, so that their dispatch cells change to the type that they see most.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int GetNumberAtFirstSite(INumbered value) => value.GetNumber();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int GetNumberAtSecondSite(INumbered value) => value.GetNumber();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int GetNumberAtThirdSite(INumbered value) => value.GetNumber();

    // The runtime stops the threads to give a dispatch cell another type. Calls on other threads must never combine the
    // type of one state of the cell with the code of another.
    private static bool DispatchWhileCellsChange()
    {
        bool correct = true;
        int phase = 0;
        var threads = new Thread[3];
        for (int i = 0; i < threads.Length; i++)
        {
            threads[i] = new Thread(() =>
            {
                INumbered[] values = [new Numbered<byte>(100), new Numbered<short>(200), new Numbered<int>(300),
                    new Numbered<long>(400), new Numbered<Int128>(500), new Numbered<Vector256<byte>>(600)];
                int[] expected = [101, 202, 304, 408, 516, 632];
                int currentPhase;
                for (int call = 0; (currentPhase = Volatile.Read(ref phase)) >= 0; call++)
                {
                    // Mostly the type of the phase, so that it wins the vote, and the others in between.
                    int index = (call % 8 == 0 ? call / 8 : currentPhase) % values.Length;
                    INumbered value = values[index];
                    if (GetNumberAtFirstSite(value) != expected[index] || GetNumberAtSecondSite(value) != expected[index] ||
                        GetNumberAtThirdSite(value) != expected[index])
                    {
                        Volatile.Write(ref correct, false);
                        return;
                    }
                }
            });
            threads[i].Start();
        }

        for (int i = 0; i < 100; i++)
        {
            Thread.Sleep(2);
            Volatile.Write(ref phase, i);
            // The runtime looks for cells to change after each collection.
            GC.Collect(0);
        }

        Volatile.Write(ref phase, -1);
        foreach (Thread thread in threads)
        {
            thread.Join();
        }
        return correct;
    }

    // More threads than the browser loads workers for, one after the other, while Main waits: a thread which ended gives
    // its worker back while the main thread waits.
    private static bool ManyThreadsWhileMainWaits()
    {
        int ran = 0;
        for (int i = 0; i < 64; i++)
        {
            var thread = new Thread(() => Interlocked.Increment(ref ran));
            thread.Start();
            thread.Join();
        }
        return ran == 64;
    }

    // The thread pool grows to its maximum on the browser while Main waits: each work item waits until all of them run.
    // The default pool of workers has room for its threads.
    private static bool ThreadPoolGrowsWhileMainWaits()
    {
        const int Count = 10;
        using var allRunning = new CountdownEvent(Count);
        var tasks = new Task<bool>[Count];
        for (int i = 0; i < Count; i++)
        {
            tasks[i] = Task.Run(() =>
            {
                allRunning.Signal();
                return allRunning.Wait(TimeSpan.FromMinutes(1));
            });
        }
        Task.WaitAll(tasks);
        foreach (Task<bool> task in tasks)
        {
            if (!task.Result)
            {
                return false;
            }
        }
        return true;
    }

    // NAOT-LLVM: WASI has no processor count API; a threaded build reports WasmProcessorCount (4 by default) and the
    // thread pool starts that many workers without waiting for starvation detection.
    private static bool ProcessorCountOnWasi()
    {
        if (!OperatingSystem.IsWasi() || Environment.GetEnvironmentVariable("DOTNET_PROCESSOR_COUNT") is not null)
        {
            return true;
        }

        int count = Environment.ProcessorCount;
        ThreadPool.GetMinThreads(out int minWorkers, out _);
        if (count != 4 || minWorkers != count)
        {
            Console.WriteLine($"ProcessorCount {count}, minimum worker threads {minWorkers}");
            return false;
        }

        // All workers run at once only if the pool started them right away: starvation detection adds a thread
        // every half second or so, which the short wait does not leave time for.
        using var allRunning = new CountdownEvent(count);
        var tasks = new Task<bool>[count];
        for (int i = 0; i < count; i++)
        {
            tasks[i] = Task.Run(() =>
            {
                allRunning.Signal();
                return allRunning.Wait(TimeSpan.FromMilliseconds(400));
            });
        }
        Task.WaitAll(tasks);
        foreach (Task<bool> task in tasks)
        {
            if (!task.Result)
            {
                return false;
            }
        }
        return true;
    }

    [InlineArray(256)]
    private struct References
    {
        private object _element;
    }

    // The references are live across the recursive call, so they are on the shadow stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseWhileSufficientStack(int depth)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return depth;
        }

        References references = default;
        object boxedDepth = depth;
        for (int i = 0; i < 256; i++)
        {
            references[i] = boxedDepth;
        }

        int result = RecurseWhileSufficientStack(depth + 1);

        GC.KeepAlive(references[depth % 256]);
        return result;
    }

    // Every thread gets its own stack limits. Allow for frame overhead and the reserve
    // kept free by TryEnsureSufficientExecutionStack.
    private static bool StackLimitsOnOtherThreads()
    {
        const int StackSize = 1024 * 1024;
        var depths = new int[2];
        Thread[] threads =
        [
            new Thread(() => depths[0] = RecurseWhileSufficientStack(0), StackSize),
            new Thread(() => depths[1] = RecurseWhileSufficientStack(0), StackSize),
        ];
        foreach (Thread thread in threads)
        {
            thread.Start();
        }
        JoinAll(threads);

        Console.WriteLine($"  TryEnsureSufficientExecutionStack returned false at depths {depths[0]} and {depths[1]}");
        int maxDepth = StackSize / (256 * IntPtr.Size);
        return depths[0] >= maxDepth / 2 && depths[0] <= maxDepth && depths[1] >= maxDepth / 2 && depths[1] <= maxDepth;
    }
}
