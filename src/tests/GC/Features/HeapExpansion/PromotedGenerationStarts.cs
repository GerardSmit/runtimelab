// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// When the GC takes a new ephemeral segment, the old one becomes a part of gen2, with the free objects that were to
// start gen1 and gen0 at its end. Here all objects survive and the last one ends at the end of a brick, so that these
// free objects are alone in the next brick, and the GC has to set the brick table for them. The project turns on heap
// verification, which checks the bricks of gen2.
//
// The allocator sets these bricks too, for some GCs after one that found an interior pointer to a condemned object. So
// the test keeps no objects on the stack, where WebAssembly has only interior pointers.

using System;
using System.Runtime.CompilerServices;

public static unsafe class PromotedGenerationStarts
{
    // A multiple of the size of a brick on every target.
    private const int BrickSize = 4096;
    // Larger than an allocation context, so that each object gets one of its own.
    private const int ObjectSize = 4 * BrickSize;
    private const int TotalSize = 64 * 1024 * 1024;

    // The sync block, the method table and the length, and on 64-bit targets the padding after it.
    private static readonly int s_arrayOverhead = 3 * sizeof(void*);
    // The free object that the GC leaves between two allocation contexts.
    private static readonly int s_gap = 3 * sizeof(void*);

    private static byte[][] s_live;
    private static int s_count;

    public static int Main()
    {
        s_live = new byte[2 * TotalSize / ObjectSize][];
        int collections = GC.CollectionCount(0);

        for (int total = 0; total < TotalSize; total += ObjectSize)
        {
            int misalignment = (int)(Allocate(ObjectSize - s_gap) % BrickSize);
            if (misalignment != 0)
            {
                // The first object after a GC: let the ones after it end at the end of a brick.
                Allocate(ObjectSize + BrickSize - misalignment - s_gap);
            }
        }

        Console.WriteLine($"{s_count} objects, {GC.CollectionCount(0) - collections} GCs");
        GC.KeepAlive(s_live);
        return 100;
    }

    // Allocates an array that takes "size" bytes and returns the address after it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nuint Allocate(int size)
    {
        byte[] array = new byte[size - s_arrayOverhead];
        s_live[s_count++] = array;
        return Unsafe.As<byte[], nuint>(ref array) + (nuint)size;
    }
}
