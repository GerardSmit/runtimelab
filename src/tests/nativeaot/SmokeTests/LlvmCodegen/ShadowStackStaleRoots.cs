// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The native LLVM targets report every GC slot of the shadow stack as a pinned interior pointer, filtered only by
// the range of the GC heap. A slot can hold a stale value that points into the space of an object the GC already
// freed, and the GC must ignore such a value instead of pinning the free object. This test leaves references to
// freed objects in live shadow stack slots and collects, with heap verification and a GC at the first visit of
// each safe point.

using System;
using System.Runtime.CompilerServices;

internal static unsafe class Program
{
    private const int SlotCount = 8;
    private const int LargeSize = 100_000;
    // Smaller than the live arrays, so that a live array allocated after a stress collection is less likely to
    // take the space of a dead one.
    private const int DeadLargeSize = 90_000;

    private static int s_failures;
    private static nint s_sink;

    private static int Main()
    {
        StaleReferencesToFreeLargeObjects();
        StaleReferencesToFreeSmallObjects();

        Console.WriteLine(s_failures == 0 ? "PASSED" : $"{s_failures} checks FAILED");
        return s_failures == 0 ? 100 : 1;
    }

    private static void Check(bool condition, string what, [CallerMemberName] string test = "")
    {
        if (!condition)
        {
            s_failures++;
            Console.WriteLine($"FAILED: {test}: {what}");
        }
    }

    // A full collection does not compact the large object heap, so the dead arrays between the live ones become
    // free objects in place, and the references keep pointing into them while the GC runs again.
    private static void StaleReferencesToFreeLargeObjects()
    {
        byte[][] live = new byte[SlotCount + 1][];
        nint* free = stackalloc nint[SlotCount];
        for (int i = 0; i < SlotCount; i++)
        {
            live[i] = Fill(new byte[LargeSize], i);
            // Half of the references point at the start of a freed object, half into its middle.
            free[i] = AddressOfNewArray(DeadLargeSize) + (i % 2 == 0 ? 0 : DeadLargeSize / 2);
        }
        live[SlotCount] = Fill(new byte[LargeSize], SlotCount);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);

        for (int i = 0; i < 6; i++)
        {
            CollectWhileHolding(free, generation: 2, compacting: i % 2 == 1);
        }

        for (int i = 0; i < live.Length; i++)
        {
            Check(IsFilled(live[i], i), $"live array {i} changed");
        }
    }

    // Small objects die between live ones; a full collection that does not compact turns them into free objects,
    // and later collections reuse, compact and promote that space while the stale references stay on the stack.
    private static void StaleReferencesToFreeSmallObjects()
    {
        const int Count = 4096;
        object[] live = new object[Count];
        nint* free = stackalloc nint[SlotCount];
        for (int round = 0; round < 16; round++)
        {
            for (int i = 0; i < Count; i++)
            {
                live[i] = Fill(new byte[16 + i % 64], round + i);
                nint dead = AddressOfNewArray(8 + i % 48);
                if (i % (Count / SlotCount) == 0)
                {
                    free[i / (Count / SlotCount)] = dead + (round % 2 == 0 ? 0 : IntPtr.Size);
                }
            }
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);

            for (int i = 0; i < 4; i++)
            {
                AllocateGarbage(round + i);
                CollectWhileHolding(free, generation: i % 3, compacting: i % 2 == 0);
            }

            for (int i = 0; i < Count; i++)
            {
                Check(IsFilled((byte[])live[i], round + i), $"live array {i} changed in round {round}");
            }
        }
    }

    // Each reference is live across the collection, so it is in a shadow stack slot when the GC scans the stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CollectWhileHolding(nint* addresses, int generation, bool compacting)
    {
        ref byte r0 = ref *(byte*)addresses[0];
        ref byte r1 = ref *(byte*)addresses[1];
        ref byte r2 = ref *(byte*)addresses[2];
        ref byte r3 = ref *(byte*)addresses[3];
        object o4 = Unsafe.As<nint, object>(ref addresses[4]);
        object o5 = Unsafe.As<nint, object>(ref addresses[5]);
        object o6 = Unsafe.As<nint, object>(ref addresses[6]);
        object o7 = Unsafe.As<nint, object>(ref addresses[7]);

        GC.Collect(generation, GCCollectionMode.Forced, blocking: true, compacting);

        Hold(ref r0, ref r1, ref r2, ref r3, o4, o5, o6, o7);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Hold(ref byte r0, ref byte r1, ref byte r2, ref byte r3, object o4, object o5, object o6, object o7)
    {
        // Only the addresses are used: the objects they pointed to are gone.
        s_sink ^= (nint)Unsafe.AsPointer(ref r0) ^ (nint)Unsafe.AsPointer(ref r1) ^ (nint)Unsafe.AsPointer(ref r2) ^ (nint)Unsafe.AsPointer(ref r3) ^
            Unsafe.As<object, nint>(ref o4) ^ Unsafe.As<object, nint>(ref o5) ^ Unsafe.As<object, nint>(ref o6) ^ Unsafe.As<object, nint>(ref o7);
    }

    // Returns the address of a new array that nothing references once this method returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint AddressOfNewArray(int length)
    {
        byte[] array = Fill(new byte[length], length);
        return Unsafe.As<byte[], nint>(ref array);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateGarbage(int seed)
    {
        for (int i = 0; i < 2048; i++)
        {
            Fill(new byte[24 + (seed + i) % 200], i);
        }
    }

    private static byte[] Fill(byte[] array, int seed)
    {
        for (int i = 0; i < array.Length; i++)
        {
            array[i] = (byte)(seed + i);
        }
        return array;
    }

    private static bool IsFilled(byte[] array, int seed)
    {
        for (int i = 0; i < array.Length; i++)
        {
            if (array[i] != (byte)(seed + i))
            {
                return false;
            }
        }
        return true;
    }
}
