// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.ConstrainedExecution;
using System.Runtime.InteropServices;
using System.Threading;

// The GC APIs on the opt-in mark-and-sweep collector (WasmGCMarkSweep=true). The Stress project
// builds the same tests with GC stress and heap verification, with smaller sizes.
internal static unsafe class WasmGCMarkSweepTests
{
    private const int MiB = 1024 * 1024;
#if STRESS
    // GC stress collects at safe points, so collection counts and generations are not exact, and a
    // collection ends a no-GC region.
    private const int Scale = 1;
    private const bool Exact = false;
#else
    private const int Scale = 8;
    private const bool Exact = true;
#endif

    private static int Main()
    {
        if (!(GC.GetConfigurationVariables().TryGetValue("WasmMarkSweep", out var enabled) && enabled is true))
        {
            Console.WriteLine("The mark-and-sweep collector was not selected.");
            return -1;
        }

        Run(nameof(TestCollectModes), TestCollectModes);
        Run(nameof(TestLatencyModes), TestLatencyModes);
        if (Exact)
            Run(nameof(TestGenerations), TestGenerations);
        Run(nameof(TestFinalizers), TestFinalizers);
        Run(nameof(TestResurrection), TestResurrection);
        if (Exact)
            Run(nameof(TestYoungFinalizers), TestYoungFinalizers);
        Run(nameof(TestMemoryInfo), TestMemoryInfo);
        Run(nameof(TestPinnedHandles), TestPinnedHandles);
        Run(nameof(TestLargeAndPinnedHeaps), TestLargeAndPinnedHeaps);
        Run(nameof(TestStaleConservativeRoots), TestStaleConservativeRoots);
        if (Exact)
            Run(nameof(TestNoGCRegion), TestNoGCRegion);
        Run(nameof(TestApiContract), TestApiContract);
        Run(nameof(TestFragmentationSoak), TestFragmentationSoak);
        return 100;
    }

    private static void Run(string name, Action test)
    {
        Console.WriteLine($"{name}...");
        test();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class Node
    {
        public Node? Next;
        public int Value;
        public byte[]? Payload;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object NewObject() => new Node { Value = 7 };

    private static void TestCollectModes()
    {
        int[] before = { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
        GC.Collect(0);
        Check(!Exact || (GC.CollectionCount(0) == before[0] + 1 && GC.CollectionCount(1) == before[1]), "Collect(0) collected Gen1.");
        GC.Collect(1);
        Check(!Exact || (GC.CollectionCount(1) == before[1] + 1 && GC.CollectionCount(2) == before[2]), "Collect(1) collected Gen2.");
        GC.Collect(2);
        Check(GC.CollectionCount(2) >= before[2] + 1, "Collect(2) did not collect Gen2.");

        // Every mode is a blocking collection on this heap; none may fail.
        GC.Collect(2, GCCollectionMode.Optimized);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.Collect(1, GCCollectionMode.Default, blocking: false);
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        Check(GC.CollectionCount(2) >= before[2] + 3, "A forced collection was skipped.");
    }

    private static void TestLatencyModes()
    {
        GCLatencyMode saved = GCSettings.LatencyMode;
        try
        {
            GCSettings.LatencyMode = GCLatencyMode.Interactive;
            Check(GCSettings.LatencyMode == GCLatencyMode.Interactive, "Could not select Interactive.");
            GCSettings.LatencyMode = GCLatencyMode.LowLatency;
            Check(GCSettings.LatencyMode == GCLatencyMode.LowLatency, "Could not select LowLatency.");
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            Check(GCSettings.LatencyMode == GCLatencyMode.LowLatency, "SustainedLowLatency requires background GC.");
            Check(WasmGCFrame(0) == 0 && WasmGCFrame(-1) == 0, "A nonpositive frame budget started GC work.");

            var old = new Node?[64 * 1024];
            GC.Collect();
            old[^1] = new Node { Value = 42 };
            int full = GC.CollectionCount(2);
            GC.Collect(0);
            Check(!Exact || GC.CollectionCount(2) == full, "LowLatency upgraded an explicit nursery collection.");
            Check(old[^1]?.Value == 42, "A nursery collection lost an old-to-young reference.");
            GC.Collect(2);
            Check(GC.CollectionCount(2) > full, "LowLatency skipped an explicit full collection.");
            Check(old[^1]?.Value == 42, "A full collection lost a retained reference.");

            if (Exact)
            {
                TestMixedBlocks();
                TestLowLatencyPressure();
                TestFrameBudget();
                Check(GC.TryStartNoGCRegion(MiB), "Could not start a no-GC region in LowLatency.");
                Check(WasmGCFrame(1000) == 0, "A frame collected inside a no-GC region.");
                bool rejected = false;
                try
                {
                    GCSettings.LatencyMode = GCLatencyMode.Batch;
                }
                catch (InvalidOperationException)
                {
                    rejected = true;
                }
                GC.EndNoGCRegion();
                Check(rejected && GCSettings.LatencyMode == GCLatencyMode.LowLatency,
                      "A no-GC region accepted a mode change or lost the previous mode.");
            }
            GCSettings.LatencyMode = GCLatencyMode.Batch;
            Check(GCSettings.LatencyMode == GCLatencyMode.Batch, "Could not select Batch.");
            Check(WasmGCFrame(1000) == 0, "Batch accepted a frame budget.");
        }
        finally
        {
            GCSettings.LatencyMode = saved;
        }
    }

    [DllImport("*", EntryPoint = "WasmGCFrame")]
    private static extern int WasmGCFrame(int budgetMicroseconds);

    private static void StartFrameCollection(bool full = false)
    {
        // Direct-to-Gen2 pressure asks LowLatency to trace the mature graph.
        int state = 0;
        for (int i = 0; i < 1024 && state == 0; i++)
        {
            GC.KeepAlive(new byte[full ? 128 * 1024 : 16 * 1024]);
            state = WasmGCFrame(1);
        }
        Check(state == 1, "The frame budget did not split the collection.");
    }

    // Keep temporary references out of the caller's conservative shadow stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GCHandle NewWeakHandle() => GCHandle.Alloc(NewObject(), GCHandleType.Weak);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UpdateFrame(Node?[] scene, GCHandle strong, GCHandle weak, int frame)
    {
        scene[0] = new Node { Value = frame };
        // The nursery barrier alone would miss this old-to-old edge.
        if (frame % 8 == 1)
            scene[1]!.Payload = new byte[100_000];
        var source = new Node?[512];
        source[0] = new Node { Value = -frame };
        source[^1] = new Node { Value = frame, Payload = new byte[123] };
        Array.Copy(source, 0, scene, scene.Length - source.Length, source.Length);
        // Shift a live run across a scan chunk while the helper may be
        // reading it. Each previous head survives only through the copy.
        Array.Copy(scene, 1008, scene, 1009, 31);
        Interlocked.Exchange(ref scene[1008], new Node { Value = frame });
        strong.Target = new Node { Value = frame, Next = new Node { Value = 37 } };
        weak.Target = scene[^1];
    }

    private static void TestFrameBudget()
    {
        // Keep enough tracing work for a small slice even with a coarse host clock.
        var scene = new Node?[64 * 1024];
        for (int i = 0; i < 16 * 1024; i++)
            scene[1] = new Node { Value = i, Next = scene[1] };
        GC.Collect();
        GC.Collect();
        Check(WasmGCFrame(1) == 0, "A fresh heap started a frame collection.");

        GCHandle strong = GCHandle.Alloc(null);
        GCHandle weak = GCHandle.Alloc(null, GCHandleType.Weak);
        GCHandle dead = NewWeakHandle();
        try
        {
            int before = GC.CollectionCount(2);
            StartFrameCollection(full: true);
            int frame = 0;
            int state = 1;
            // A tight loop of nonblocking polls can finish before the
            // background worker is scheduled. Bound the wait by time.
            long start = Stopwatch.GetTimestamp();
            while (state == 1 && Stopwatch.GetElapsedTime(start).TotalSeconds < 10)
            {
                if (frame < 32)
                    UpdateFrame(scene, strong, weak, ++frame);
                state = WasmGCFrame(frame < 32 ? 1 : 1000);
            }
            Check(state == 2 && GC.CollectionCount(2) > before, "The full frame collection did not finish.");
            Check(dead.Target == null, "A frame collection kept a weak-only target alive.");
            GC.Collect(0);
            GC.Collect();
            Check(scene[0]?.Value == frame && scene[1]?.Payload?.Length == 100_000 && scene[^512]?.Value == -frame &&
                  scene[^1]?.Value == frame && scene[^1]?.Payload?.Length == 123,
                  "A frame collection lost a scalar or bulk array write.");
            Check(weak.Target == scene[^1] && strong.Target is Node target &&
                  target.Value == frame && target.Next?.Value == 37, "A frame collection lost a changed handle.");
            for (int i = 0; i < frame; i++)
                Check(scene[1008 + i]?.Value == frame - i, "A frame collection lost an overlapping array copy.");
        }
        finally
        {
            dead.Free();
            weak.Free();
            strong.Free();
        }

        StartFrameCollection();
        scene[0] = new Node { Value = 42 };
        GC.Collect(0);
        Check(scene[0]?.Value == 42, "An explicit collection interrupted a frame and lost a young object.");
        // A 1 us budget sweeps only a few blocks per call, even on a
        // frozen clock. Cross the final root scan with a young survivor.
        scene[2] = new Node { Value = 73 };
        int collections = GC.CollectionCount(0);
        StartFrameCollection();
        int pending = 1;
        long sweepStart = Stopwatch.GetTimestamp();
        while (pending == 1 && collections == GC.CollectionCount(0) && Stopwatch.GetElapsedTime(sweepStart).TotalSeconds < 10)
            pending = WasmGCFrame(1);
        Check(pending == 1 && collections < GC.CollectionCount(0) && GC.GetGeneration(scene[2]!) == 1,
              "The sweep did not yield with a promoted survivor.");
        scene[2]!.Next = new Node { Value = 91, Payload = new byte[48 * 1024] };
        GC.Collect(0);
        Check(scene[2]?.Value == 73 && scene[2]?.Next?.Value == 91 && scene[2]?.Next?.Payload?.Length == 48 * 1024,
              "An interrupted sweep lost a newly allocated object.");
        StartFrameCollection();
        GCSettings.LatencyMode = GCLatencyMode.Batch;
        Check(WasmGCFrame(1) == 0, "Batch continued a pending frame.");
        GC.Collect();
        GCSettings.LatencyMode = GCLatencyMode.LowLatency;
        int count = 0;
        for (Node? node = scene[1]; node != null; node = node.Next)
            count++;
        Check(count == 16 * 1024, "An interrupted frame lost part of the graph.");
    }

    private static void TestMixedBlocks()
    {
        // Spread the survivors across otherwise empty blocks, then refill
        // their holes. All allocations here start in the nursery.
        GC.Collect();
        GC.Collect();
        byte[]?[] cache = new byte[512][];
        for (int i = 0; i < cache.Length; i++)
        {
            var entry = new byte[8192];
            entry[0] = (byte)i;
            cache[i] = entry;
        }
        for (int i = 0; i < cache.Length; i++)
            if (i % 5 != 0)
                cache[i] = null;
        GC.Collect();
        GC.Collect();

        int young = GC.CollectionCount(0);
        int full = GC.CollectionCount(2);
        for (int i = 0; i < 1024 && GC.CollectionCount(0) == young; i++)
            cache[1] = new byte[8192];
        Check(GC.CollectionCount(2) > full, "LowLatency did not trace the sparse mixed heap.");
        for (int i = 0; i < cache.Length; i += 5)
            Check(cache[i]?[0] == (byte)i, "Mixed-block collection lost a survivor.");
    }

    private static void TestLowLatencyPressure()
    {
        // Establish a steady allocation budget of about 6 MiB. A mature
        // reference array with a single dirty card should stay cheap to scan.
        var cache = new Node?[6 * MiB / IntPtr.Size];
        GC.Collect();
        GC.Collect();
        int young = GC.CollectionCount(0);
        int full = GC.CollectionCount(2);
        // Use small buffers so unused block tails do not trigger the
        // independent limit on committed growth.
        for (int i = 0; i < 2048 && GC.CollectionCount(0) == young; i++)
            cache[0] = new Node { Payload = new byte[4096] };
        Check(GC.CollectionCount(0) > young && GC.CollectionCount(2) == full,
              "LowLatency did not use the nursery for transient allocations.");

        // This time spend most of the same budget directly in Gen2, then
        // cross the budget with a small allocation.
        GC.Collect();
        GC.Collect();
        young = GC.CollectionCount(0);
        full = GC.CollectionCount(2);
        var large = new byte[4 * MiB];
        Check(GC.CollectionCount(0) == young, "The large allocation triggered collection too early.");
        int count = 0;
        while (count < 512 && GC.CollectionCount(0) == young)
        {
            cache[count * 1024] = new Node { Value = count, Payload = new byte[16 * 1024] };
            count++;
        }
        Check(GC.CollectionCount(2) > full, "LowLatency did not collect Gen2 after direct Gen2 allocation pressure.");
        for (int i = 0; i < count; ++i)
        {
            Node? entry = cache[i * 1024];
            Check(entry != null && entry.Value == i && entry.Payload?.Length == 16 * 1024,
                  "An automatic collection lost a cache entry.");
        }
        GC.KeepAlive(large);
    }

    private static void TestGenerations()
    {
        // Survivors of an explicit collection are promoted one generation.
        object young = NewObject();
        Check(GC.GetGeneration(young) == 0, "A new object is not in Gen0.");
        GC.Collect(0);
        Check(GC.GetGeneration(young) == 1, "A Gen0 survivor was not promoted to Gen1.");
        GC.Collect(1);
        Check(GC.GetGeneration(young) == 2, "A Gen1 survivor was not promoted to Gen2.");
        GC.Collect(0);
        Check(GC.GetGeneration(young) == 2, "A Gen2 object changed generation.");
        Check(GC.MaxGeneration == 2, "Unexpected MaxGeneration.");
    }

    private static int s_finalized;
    private static int s_criticalFinalized;
    private static Resurrected? s_resurrected;

    private class Finalizable
    {
        public readonly byte[] Data = new byte[64];

        ~Finalizable() => s_finalized++;
    }

    private sealed class CriticalFinalizable : CriticalFinalizerObject
    {
        ~CriticalFinalizable() => s_criticalFinalized++;
    }

    private sealed class Resurrected
    {
        public int Finalizations;
        public Node Graph = new Node { Value = 42, Next = new Node { Value = 43, Payload = new byte[1000] } };

        ~Resurrected()
        {
            Finalizations++;
            s_resurrected = this;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateFinalizable(int count, bool suppress)
    {
        for (int i = 0; i < count; i++)
        {
            var obj = new Finalizable();
            if (suppress)
                GC.SuppressFinalize(obj);
        }
        for (int i = 0; i < count / 4; i++)
            GC.KeepAlive(new CriticalFinalizable());
    }

    private static void CollectAndFinalize()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private static void TestFinalizers()
    {
        s_finalized = s_criticalFinalized = 0;
        AllocateFinalizable(1000, suppress: false);
        AllocateFinalizable(1000, suppress: true);
        CollectAndFinalize();
        // The conservative shadow stack scan may keep a few objects alive.
        Check(s_finalized >= 990 && s_finalized <= 1000, $"Finalized {s_finalized} of 1000 objects.");
        Check(s_criticalFinalized >= 490 && s_criticalFinalized <= 500, $"Finalized {s_criticalFinalized} of 500 critical objects.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateResurrected() => new Resurrected();

    // Objects are only referenced from statics and from frames that have returned, so the conservative scan of
    // the shadow stack does not keep them alive.
    private static void TestResurrection()
    {
        s_resurrected = null;
        CreateResurrected();
        CollectAndFinalize();
        CheckResurrected(1);
        // The resurrected graph must be intact even though it was unreachable when the finalizer was queued.
        for (int i = 0; i < 64; i++)
            GC.KeepAlive(new byte[4096]);
        GC.Collect();
        CheckResurrected(1);

        // A registered resurrected object is finalized again; it then stays dead.
        ReRegisterResurrected();
        CollectAndFinalize();
        CheckResurrected(2);
        s_resurrected = null;
        CollectAndFinalize();
        Check(s_resurrected == null, "An object was finalized without being registered.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckResurrected(int finalizations)
    {
        Resurrected? obj = s_resurrected;
        Check(obj != null && obj.Finalizations == finalizations, $"The object was not finalized {finalizations} times.");
        Check(obj!.Graph.Value == 42 && obj.Graph.Next!.Value == 43 && obj.Graph.Next.Payload!.Length == 1000,
              "A resurrected graph was corrupted.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReRegisterResurrected()
    {
        GC.ReRegisterForFinalize(s_resurrected!);
        s_resurrected = null;
    }

    // The finalization queue is aged with the objects: a nursery pass finalizes young objects without
    // treating promoted ones as dead.
    private static void TestYoungFinalizers()
    {
        var old = new Finalizable();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Check(GC.GetGeneration(old) == 1, "The old finalizable object was not promoted.");
        s_finalized = 0;
        AllocateFinalizable(200, suppress: false);
        GC.Collect(0);
        GC.WaitForPendingFinalizers();
        Check(s_finalized >= 190 && s_finalized <= 200, $"A nursery pass finalized {s_finalized} of 200 young objects.");
        GC.Collect(0);
        GC.WaitForPendingFinalizers();
        Check(s_finalized <= 200 && old.Data.Length == 64, "A nursery pass finalized a live old object.");
        GC.KeepAlive(old);
    }

    private static void TestMemoryInfo()
    {
        var live = new byte[64][];
        for (int i = 0; i < live.Length; i++)
            live[i] = new byte[16 * 1024];
        GC.Collect();
        GCMemoryInfo full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        GCMemoryInfo any = GC.GetGCMemoryInfo();
        Check(full.Generation == 2 && (!Exact || full.Index == any.Index), "The last full collection is not reported.");
        Check(full.HeapSizeBytes >= MiB && full.TotalCommittedBytes >= full.HeapSizeBytes, "Implausible heap or committed size.");
        Check(full.PromotedBytes >= MiB, $"Promoted only {full.PromotedBytes} bytes.");
        Check(full.FragmentedBytes >= 0 && full.FragmentedBytes <= full.HeapSizeBytes, "Implausible fragmentation.");
        Check(full.TotalAvailableMemoryBytes > 0 && full.MemoryLoadBytes > 0, "No memory load.");
        Check(!full.Compacted && !full.Concurrent, "This heap neither compacts nor collects concurrently.");
        Check(full.GenerationInfo.Length == 5 && full.PauseDurations.Length == 2, "Unexpected info shape.");
        Check(full.PauseDurations[0] >= TimeSpan.Zero && full.PauseTimePercentage >= 0, "Negative pause.");

        GC.Collect(0);
        GCMemoryInfo young = GC.GetGCMemoryInfo(GCKind.Ephemeral);
        Check(young.Generation == 0 && (!Exact || young.Index > full.Index), "The last nursery collection is not reported.");
        Check(GC.GetGCMemoryInfo(GCKind.Background).Index == 0, "A background collection was reported.");

        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        GC.KeepAlive(new byte[100_000]);
        Check(GC.GetTotalAllocatedBytes(precise: true) >= allocated + 100_000, "The large allocation was not counted.");
        Check(GC.GetTotalMemory(false) > 0, "No memory in use.");
        GC.KeepAlive(live);
    }

    private static void TestPinnedHandles()
    {
        var handles = new GCHandle[32];
        var addresses = new nint[handles.Length];
        for (int i = 0; i < handles.Length; i++)
        {
            var array = new byte[i * 997 + 1];
            array.AsSpan().Fill((byte)i);
            handles[i] = GCHandle.Alloc(array, GCHandleType.Pinned);
            addresses[i] = handles[i].AddrOfPinnedObject();
        }
        for (int round = 0; round < 4; round++)
        {
            for (int i = 0; i < 2000; i++)
                GC.KeepAlive(new Node { Payload = new byte[i % 300] });
            GC.Collect(round % 3);
            for (int i = 0; i < handles.Length; i++)
            {
                var array = (byte[])handles[i].Target!;
                Check(handles[i].AddrOfPinnedObject() == addresses[i], "A pinned object moved.");
                Check(array.AsSpan().IndexOfAnyExcept((byte)i) < 0, "A pinned object was overwritten.");
            }
        }
        foreach (GCHandle handle in handles)
            handle.Free();
        GC.Collect();
    }

    private static void TestLargeAndPinnedHeaps()
    {
        // Objects of at least 85000 bytes and pinned allocations start in Gen2, like on the LOH and POH.
        var large = new object?[30_000];
        Check(GC.GetGeneration(large) == 2, "A large object did not start in Gen2.");
        var medium = new byte[40_000];
        Check(!Exact || GC.GetGeneration(medium) == 0, "A 40 KB array did not start in Gen0.");
        int[] pinned = GC.AllocateArray<int>(100, pinned: true);
        Check(GC.GetGeneration(pinned) == 2, "A pinned allocation did not start in Gen2.");
        byte[] uninitialized = GC.AllocateUninitializedArray<byte>(200_000);
        Check(GC.GetGeneration(uninitialized) == 2, "A large uninitialized array did not start in Gen2.");

        // References from the Gen2 array to young objects survive nursery passes.
        for (int i = 0; i < large.Length; i += 7)
            large[i] = new Node { Value = i };
        GC.Collect(0);
        GC.Collect(0);
        for (int i = 0; i < 4000; i++)
            GC.KeepAlive(new Node { Value = -1 });
        GC.Collect(1);
        for (int i = 0; i < large.Length; i += 7)
            Check(((Node)large[i]!).Value == i, "A young object referenced only from a large object was lost.");

        fixed (int* p = pinned)
        {
            nint address = (nint)p;
            GC.Collect();
            fixed (int* q = pinned)
                Check((nint)q == address, "A pinned array moved.");
        }

        // A dead large object is freed by a full collection.
        long before = GC.GetGCMemoryInfo().HeapSizeBytes;
        DropLarge();
        GC.Collect();
        Check(GC.GetGCMemoryInfo().HeapSizeBytes < before + 8 * MiB, "Dead large objects were kept.");
        GC.KeepAlive(large);
        GC.KeepAlive(uninitialized);
        GC.KeepAlive(medium);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DropLarge()
    {
        for (int i = 0; i < 16; i++)
            GC.KeepAlive(new byte[MiB]);
    }

    // Addresses of objects that died, of free space, of block headers and of reused memory stay in a buffer
    // on the conservatively scanned stack. The collector must ignore or pin them without corrupting the heap.
    private static void TestStaleConservativeRoots()
    {
        nint* stale = stackalloc nint[512];
        FillStale(stale, 512);
        for (int round = 0; round < 6; round++)
        {
            var keep = new Node[256];
            for (int i = 0; i < keep.Length; i++)
                keep[i] = new Node { Value = i, Payload = new byte[i * 13 % 2000] };
            for (int i = 0; i < 4000; i++)
                GC.KeepAlive(new Node { Value = -i, Payload = new byte[i % 64] });
            GC.KeepAlive(new byte[100_000 + round]);
            GC.Collect(round % 3);
            for (int i = 0; i < keep.Length; i++)
                Check(keep[i].Value == i && keep[i].Payload!.Length == i * 13 % 2000, "Live object corrupted by stale roots.");
            if (round == 3)
                FillStale(stale, 512);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillStale(nint* stale, int count)
    {
        int n = 0;
        while (n + 4 <= count)
        {
            object small = new Node { Payload = new byte[n % 500] };
            object large = new byte[90_000];
            nint a = Unsafe.As<object, nint>(ref small);
            nint b = Unsafe.As<object, nint>(ref large);
            stale[n++] = a;                 // object start
            stale[n++] = a + 4 + n % 16;    // interior or past the end
            stale[n++] = b - 64;            // block header
            stale[n++] = b + 50_000;        // interior of a large object
        }
    }

    private static void TestNoGCRegion()
    {
        int gen0 = GC.CollectionCount(0);
        Check(GC.TryStartNoGCRegion(4 * MiB, lohSize: 2 * MiB), "Could not start a no-GC region.");
        Check(GCSettings.LatencyMode == GCLatencyMode.NoGCRegion, "Not in a no-GC region.");
        var small = new List<byte[]>();
        for (int i = 0; i < 1000; i++)
            small.Add(new byte[1000 + i % 1000]);
        var large = new List<byte[]>();
        for (int i = 0; i < 18; i++)
            large.Add(new byte[100_000]);
        Check(GC.CollectionCount(0) == gen0, "A collection happened inside the no-GC region.");
        GC.EndNoGCRegion();

        // Without a known LOH size the total is allowed for each kind.
        Check(GC.TryStartNoGCRegion(2 * MiB), "Could not start a no-GC region without a LOH size.");
        for (int i = 0; i < 18; i++)
            large.Add(new byte[100_000]);
        Check(GC.CollectionCount(0) == gen0, "A collection happened inside the second no-GC region.");
        GC.EndNoGCRegion();

        // The finalizer runs the callback once the region has allocated the given size.
        bool called = false;
        Check(GC.TryStartNoGCRegion(2 * MiB), "Could not start a no-GC region with a callback.");
        GC.RegisterNoGCRegionCallback(MiB, () => called = true);
        for (int i = 0; i < 1200; i++)
            small.Add(new byte[1000]);
        GC.EndNoGCRegion();
        GC.WaitForPendingFinalizers();
        Check(called || !Exact, "The no-GC region callback was not called.");

        // Exceeding the budget ends the region with a collection.
        Check(GC.TryStartNoGCRegion(MiB), "Could not start a small no-GC region.");
        for (int i = 0; i < 64; i++)
            large.Add(new byte[100_000]);
        bool threw = false;
        try
        {
            GC.EndNoGCRegion();
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        Check(threw && GC.CollectionCount(0) > gen0, "Exceeding the no-GC budget did not end the region.");
        GC.KeepAlive(small);
        GC.KeepAlive(large);
    }

    private static void TestApiContract()
    {
        GC.RegisterForFullGCNotification(10, 10);
        GC.Collect();
        Check(GC.WaitForFullGCComplete(0) == GCNotificationStatus.Succeeded, "The full collection was not reported.");
        Check(!Exact || GC.WaitForFullGCComplete(0) == GCNotificationStatus.Timeout, "A full collection was reported twice.");
        GC.CancelFullGCNotification();
        Check(GC.WaitForFullGCApproach(0) == GCNotificationStatus.Canceled, "The notification was not cancelled.");

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        Check(GCSettings.LargeObjectHeapCompactionMode == GCLargeObjectHeapCompactionMode.CompactOnce, "The LOH compaction mode was lost.");
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.Default;

        // Without a hard limit, refreshing the limits succeeds.
        GC.RefreshMemoryLimit();
    }

    // Allocates a mix of sizes, keeps a changing quarter of them alive and checks that the committed memory
    // stays bounded by a multiple of the live data. The collector does not move objects, so this measures how
    // well it reuses holes.
    private static void TestFragmentationSoak()
    {
        var random = new Random(1234);
        const int Slots = 1024;
        var live = new byte[]?[Slots];
        long liveBytes = 0;
        long peakCommitted = 0;
        long peakMemory = 0;
        int rounds = 30 * Scale;
        for (int round = 0; round < rounds; round++)
        {
            for (int i = 0; i < 1000; i++)
            {
                int size = random.Next(10) switch
                {
                    < 6 => random.Next(16, 512),
                    < 9 => random.Next(512, 16 * 1024),
                    _ => random.Next(16 * 1024, 120 * 1024),
                };
                var array = new byte[size];
                array[0] = (byte)size;
                array[^1] = (byte)(size >> 8);
                if (random.Next(4) == 0)
                {
                    int slot = random.Next(Slots);
                    liveBytes += size - (live[slot]?.Length ?? 0);
                    live[slot] = array;
                }
            }
            if (round % 8 == 7)
            {
                GC.Collect();
                GCMemoryInfo info = GC.GetGCMemoryInfo();
                peakCommitted = Math.Max(peakCommitted, info.TotalCommittedBytes);
                peakMemory = Math.Max(peakMemory, info.MemoryLoadBytes);
                // Live data plus the cached budget and the unusable tails of partly used blocks.
                Check(info.TotalCommittedBytes <= 3 * liveBytes + 24 * MiB,
                      $"Committed {info.TotalCommittedBytes} bytes for {liveBytes} live bytes in round {round}.");
                // Linear memory never shrinks and also holds the runtime and the C heap.
                Check(info.MemoryLoadBytes <= 4 * liveBytes + 64 * MiB,
                      $"Linear memory grew to {info.MemoryLoadBytes} bytes for {liveBytes} live bytes in round {round}.");
            }
        }
        foreach (byte[]? array in live)
        {
            if (array != null)
                Check(array[0] == (byte)array.Length && array[^1] == (byte)(array.Length >> 8), "Soak data corrupted.");
        }
        GC.Collect();
        GCMemoryInfo end = GC.GetGCMemoryInfo();
        Console.WriteLine($"Soak: live {liveBytes / 1024} KiB, peak committed {peakCommitted / 1024} KiB, " +
                          $"peak linear memory {peakMemory / 1024} KiB, end committed {end.TotalCommittedBytes / 1024} KiB, " +
                          $"fragmentation {end.FragmentedBytes / 1024} KiB");
        GC.KeepAlive(live);
    }
}
