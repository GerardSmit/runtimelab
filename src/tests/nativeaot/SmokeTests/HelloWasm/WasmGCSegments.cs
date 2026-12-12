// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;

internal static class WasmGCSegments
{
    private const int MiB = 1024 * 1024;

    private static int Main()
    {
        // The size policy applies only to the unconfigured single-threaded
        // heap. Exercise growth and reuse on all heaps.
        bool defaultHeap = true;
#if WASM_THREADS
        defaultHeap = false;
#endif
        foreach (string key in Environment.GetEnvironmentVariables().Keys)
        {
            if (key is "DOTNET_GCSegmentSize" or "DOTNET_GCgen0size" or "DOTNET_GCGen0MaxBudget" or "DOTNET_GCStress" ||
                key.StartsWith("DOTNET_GCHeapHardLimit", StringComparison.Ordinal))
                defaultHeap = false;
        }

        // GetGCMemoryInfo describes the last collection. Capture the count before
        // formatting any output, then allocate half of the 1 MiB Gen0 budget.
        GC.Collect();
        long committed = GC.GetGCMemoryInfo().TotalCommittedBytes;
        int before = GC.CollectionCount(0);
        for (int i = 0; i < 128; i++)
            GC.KeepAlive(new byte[4096]);
        int collections = GC.CollectionCount(0) - before;

        Console.WriteLine($"Initial GC commit: {committed} bytes, Gen0 collections for 512 KiB: {collections}");
        // Allow some headroom for startup, but catch three full 16 MiB segments.
        if (committed <= 0 || (defaultHeap && (committed > 24 * MiB || collections != 0)))
            return -1;

        // Workstation limits a no-GC request to one 4 MiB SOH segment.
        // Allocate 9 MiB in six regions there and in one on the Wasm heap.
        bool markSweep = GC.GetConfigurationVariables().TryGetValue("WasmMarkSweep", out var enabled) && enabled is true;
        int regions = markSweep ? 1 : 6;
        for (int region = 0; region < regions; ++region)
        {
            if (!GC.TryStartNoGCRegion((markSweep ? 11 : 3) * MiB, lohSize: MiB))
                return -1;
            for (int i = 0; i < 144 / regions; i++)
                GC.KeepAlive(new byte[64 * 1024]);
            GC.EndNoGCRegion();
        }

        ExerciseSegments();
        GC.Collect();
        ExerciseSegments();
        return 100;
    }

    // Drop the roots from the conservatively scanned shadow stack before collecting and
    // allocating again, so the allocator can reuse blocks containing nonzero data.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExerciseSegments()
    {
        // Keep 10 MiB of small objects live, then outgrow the initial large and pinned segments.
        const int SmallCount = 160;
        var arrays = new byte[SmallCount + 2][];
        for (int i = 0; i < arrays.Length; i++)
        {
            byte[] array = i switch
            {
                SmallCount => new byte[5 * MiB],
                SmallCount + 1 => GC.AllocateArray<byte>(5 * MiB, pinned: true),
                _ => new byte[64 * 1024],
            };
            if (array.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
                throw new Exception($"Array {i} was not zero-initialized.");

            array.AsSpan().Fill((byte)(i + 1));
            arrays[i] = array;
        }

        GC.Collect();
        for (int i = 0; i < arrays.Length; i++)
        {
            if (arrays[i].AsSpan().IndexOfAnyExcept((byte)(i + 1)) >= 0)
                throw new Exception($"Array {i} changed during collection.");
        }
    }
}
