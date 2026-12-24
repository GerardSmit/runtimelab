// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// A compacting GC puts a free object in front of an object that it moves, larger where that keeps the alignment to
// 8 bytes. It leaves the object in place after all if a pinned object follows too closely, and must then not put
// anything in front of it: the brick table would point to that free object, in the middle of another one. The next
// search for an object from there does not end, so this test hangs when that goes wrong.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static unsafe class Program
{
    private const int BrickSize = 2048;
    // The method table pointer, the length and the word in front of the next object.
    private const int ArrayOverhead = 12;

    private static readonly object[] s_objects = new object[2];
    private static GCHandle s_before;
    private static GCHandle s_after;
    private static object s_garbage;

    private static int Main()
    {
        // The allocator continues in another place now and then, which spoils the layout, so repeat until it was right
        // often enough.
        int rounds = 0;
        int laidOut = 0;
        for (; laidOut < 30 && rounds < 1000; rounds++)
        {
            // The free object has 12 bytes. It is in the brick before if the object starts less than that behind the
            // boundary.
            if (Allocate(distanceToBrick: rounds % 3 * 4))
            {
                laidOut++;
            }

            // The first GC puts the start of generation 0 in front of the object, the second one takes the free object
            // for the start of the last brick, and the third one searches from there.
            Collect(GetPinned());

            if (!IsIntact())
            {
                Console.WriteLine("The object changed");
                return 1;
            }
            Free();
        }

        Console.WriteLine($"{laidOut} of {rounds} allocations have the layout to test");
        return laidOut == 30 ? 100 : 2;
    }

    private sealed class TwoInts
    {
        public int First;
        public int Second;
    }

    // Allocates a pinned array, an object of 16 bytes that is dead, the array to test, and a pinned array.
    // None of them may stay in a shadow stack slot, which would pin the array to test.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Allocate(int distanceToBrick)
    {
        nint next = AddressOf(new object()) + 12;
        nint brick = (next + 64 + BrickSize) & ~(nint)(BrickSize - 1);
        nint size = brick + distanceToBrick - 16 - next;

        byte[] before = new byte[size - ArrayOverhead];
        object dead = new TwoInts();
        byte[] array = new byte[1000];
        byte[] after = new byte[20];
        array[0] = 42;

        s_before = GCHandle.Alloc(before, GCHandleType.Pinned);
        s_after = GCHandle.Alloc(after, GCHandleType.Pinned);
        s_objects[0] = array;
        s_objects[1] = after;

        return AddressOf(before) == next &&
            AddressOf(dead) == next + size &&
            AddressOf(array) == brick + distanceToBrick &&
            AddressOf(after) == brick + distanceToBrick + array.Length + ArrayOverhead;
    }

    // The pinned array is in a shadow stack slot, so each GC searches for the start of it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Collect(object pinned)
    {
        for (int i = 0; i < 4; i++)
        {
            AllocateGarbage();
            GC.Collect(0, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        GC.KeepAlive(pinned);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateGarbage()
    {
        for (int i = 0; i < 16; i++)
        {
            s_garbage = new byte[1000];
        }
        s_garbage = null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object GetPinned() => s_objects[1];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsIntact() => ((byte[])s_objects[0])[0] == 42;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Free()
    {
        s_before.Free();
        s_after.Free();
        s_objects.AsSpan().Clear();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint AddressOf(object value) => *(nint*)&value;
}
