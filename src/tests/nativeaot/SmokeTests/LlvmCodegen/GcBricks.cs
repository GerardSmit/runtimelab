// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The shadow stack reports its slots to the GC as interior pointers, so the GC has to find the start of the object.
// It looks in the brick table for an object close before the pointer, and walks over the objects from there. A brick
// covers 2 KB. It has the offset of an object in it, or how many bricks to go back. This test reads that table while
// it allocates, and checks that such a walk always starts close to a new object.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static unsafe class Program
{
    private const int BrickSize = 2048;
    // The card table has a byte for this many bytes of the heap (LOG2_CLUMP_SIZE).
    private const int CardByteShift = 10;
    // The allocator hands out generation 0 in pieces of about 8 KB.
    private const nuint MaxDistance = 64 * 1024;

    private static nuint* s_cardTable;
    private static nuint* s_lowestAddress;
    private static nuint* s_highestAddress;
    private static nuint s_maxDistance;
    private static nuint s_lastBrick;
    private static int s_checked;

    private static int Main()
    {
        // The project exports these variables of the runtime.
        nint program = NativeLibrary.GetMainProgramHandle();
        s_cardTable = (nuint*)NativeLibrary.GetExport(program, "g_card_table");
        s_lowestAddress = (nuint*)NativeLibrary.GetExport(program, "g_lowest_address");
        s_highestAddress = (nuint*)NativeLibrary.GetExport(program, "g_highest_address");

        // The GC keeps the bricks of generation 0 up to date once it had to look for the start of an object.
        Allocate(3, check: false);
        Allocate(30, check: true);

        Console.WriteLine($"Checked {s_checked} addresses, the longest walk is {s_maxDistance} bytes");
        return s_checked > 1000 && s_maxDistance <= MaxDistance ? 100 : 1;
    }

    private sealed class Node
    {
        public Node Next;
        public int Value;
    }

    // The last node is live in every GC, and pinned at the end of generation 0. Allocation then fills the free space
    // in front of it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Allocate(int collections, bool check)
    {
        Node head = null;
        int end = GC.CollectionCount(0) + collections;
        for (int i = 0; GC.CollectionCount(0) < end; i++)
        {
            head = new Node { Next = (i & 63) == 0 ? null : head, Value = i };
            if (check)
            {
                CheckWalk(*(nuint*)&head);
            }
        }
        GC.KeepAlive(head);
    }

    // The first part of "gc_heap::find_first_object". It does not allocate, so there is no GC while it runs.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckWalk(nuint address)
    {
        nuint lowest = *s_lowestAddress;
        nuint brick = (address - lowest) / BrickSize;
        if (brick == s_lastBrick)
        {
            return;
        }
        s_lastBrick = brick;

        short* bricks = GetBrickTable(lowest);
        nint previous = (nint)brick - 1;
        while (previous >= 0 && bricks[previous] < 0)
        {
            previous += bricks[previous];
        }
        nuint start = previous < 0 ? lowest : lowest + (nuint)previous * BrickSize + (nuint)Math.Max(bricks[previous] - 1, 0);
        s_maxDistance = Math.Max(s_maxDistance, address - start);
        s_checked++;
    }

    // The "card_table_info" in front of the card table has the bounds of the heap, followed by the brick table.
    private static short* GetBrickTable(nuint lowest)
    {
        nuint* table = (nuint*)(*s_cardTable + (lowest >> CardByteShift));
        for (int i = 2; i < 16; i++)
        {
            if (table[-i - 1] == lowest && table[-i] == *s_highestAddress)
            {
                return (short*)table[-i + 1];
            }
        }
        Environment.FailFast("The layout of card_table_info has changed");
        return null;
    }
}
