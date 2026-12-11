// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Reserving memory allocates it on WebAssembly and the linear memory never shrinks, so the GC heap must not reserve
// memory for the whole hard limit up front. The project sets a hard limit that is a large part of the linear memory.
internal static unsafe class Program
{
    private const int Pass = 100;
    private const int Fail = -1;

    private const long MiB = 1024 * 1024;
    // Large objects that fill the default 16 MiB segments without leaving much at their ends.
    private const int ChunkSize = 768 * 1024;

    // What the runtime needs at startup, independently of the limit: the initial GC segments, the rest of the
    // runtime and the program.
    private const long MaxStartupMemory = 128 * MiB;

    // What may be reserved but not committed at the limit, as a fraction of the limit: the initial segments that the
    // program does not use, the ends of the other segments, the GC's own data and the rest of the runtime.
    private const int MaxMemoryOverLimitDivisor = 8;

    // How much more memory refilling the heap may take.
    private const long MaxMemoryGrowthOnRefill = 16 * MiB;

    // Only referenced from statics so that the memory can be reliably released (the shadow stack is scanned
    // conservatively).
    private static byte[]?[]? s_chunks;
    private static byte[]? s_largeArray;

    [DllImport("*")]
    private static extern void* sbrk(nint increment);

    // The end of the memory that malloc, and through it the GC, has taken from the linear memory.
    private static long MemoryInUse => (long)(nuint)sbrk(0);

    private static int Main()
    {
        long startupMemory = MemoryInUse;

        bool success = true;
        long limit = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        string? configuredLimit = AppContext.GetData("System.GC.HeapHardLimit") as string;
        success &= Check(configuredLimit != null && limit == long.Parse(configuredLimit),
            $"hard limit of {configuredLimit} applied ({limit / MiB} MiB)");
        success &= Check(startupMemory <= MaxStartupMemory, $"started with {startupMemory / MiB} MiB of memory");

        success &= Check(AllocateLargeArray(limit / 2), $"allocated an array of {limit / 2 / MiB} MiB");
        s_largeArray = null;
        GC.Collect();

        int chunkCount = (int)(limit / ChunkSize);
        s_chunks = new byte[chunkCount][];
        int allocated = FillHeap();
        long memoryAtLimit = MemoryInUse;
        long committedAtLimit = GC.GetGCMemoryInfo().TotalCommittedBytes;
        success &= Check(allocated < chunkCount, $"OutOfMemoryException after allocating {allocated * (long)ChunkSize / MiB} MiB");
        success &= Check(allocated >= chunkCount * 3L / 4, "most of the limit was usable");
        success &= Check(committedAtLimit <= limit, $"committed {committedAtLimit / MiB} MiB at the limit");
        success &= Check(memoryAtLimit <= limit + limit / MaxMemoryOverLimitDivisor, $"used {memoryAtLimit / MiB} MiB of memory at the limit");

        Array.Clear(s_chunks);
        GC.Collect();
        int reallocated = FillHeap();
        success &= Check(reallocated >= allocated * 3L / 4, $"allocated {reallocated * (long)ChunkSize / MiB} MiB again after releasing the heap");
        long memoryAfterRefill = MemoryInUse;
        success &= Check(memoryAfterRefill <= memoryAtLimit + MaxMemoryGrowthOnRefill, $"used {memoryAfterRefill / MiB} MiB of memory after refilling the heap");

        Array.Clear(s_chunks);
        s_chunks = null;
        GC.Collect();

        return success ? Pass : Fail;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool AllocateLargeArray(long size)
    {
        try
        {
            byte[] array = new byte[size];
            array[0] = 1;
            array[^1] = 1;
            s_largeArray = array;
            return true;
        }
        catch (OutOfMemoryException)
        {
            return false;
        }
    }

    // Allocates chunks until the heap is exhausted and returns how many it allocated. Nothing may allocate in
    // between, so the results are only printed afterwards.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FillHeap()
    {
        byte[]?[] chunks = s_chunks!;
        int count = 0;
        try
        {
            while (count < chunks.Length)
            {
                byte[] chunk = new byte[ChunkSize];
                chunk[0] = 1;
                chunks[count++] = chunk;
            }
        }
        catch (OutOfMemoryException)
        {
        }

        return count;
    }

    private static bool Check(bool condition, string description)
    {
        Console.WriteLine((condition ? "Ok: " : "Failed: ") + description);
        return condition;
    }
}
