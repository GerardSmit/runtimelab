// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Memory that LLVM may read later than the program does, and memory that the program reads before writing it.

using System;
using System.Runtime.CompilerServices;

internal static unsafe partial class Program
{
    private sealed class ArrayHolder
    {
        public int[] Array;
        public object Object;
        public int Result;
    }

    private static int s_taken;

    // The load of the length is the last use of the array, so nothing keeps the array alive during the collection.
    // LLVM moved the load to the branch behind the call, where it read the memory of another object. The branch stores a
    // field because LLVM would make a select of it otherwise, and because a call would add a GC poll, which splits it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LengthBeforeCollection(ArrayHolder holder, int limit)
    {
        int length = holder.Array.Length;
        int allocated = ReplaceObjects(holder);
        if (allocated >= limit)
        {
            holder.Result = length;
            return length;
        }
        return -1;
    }

    // The same for the method table, which the type check reads.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TypeBeforeCollection(ArrayHolder holder, int limit)
    {
        bool isVersion = holder.Object.GetType() == typeof(Version);
        int allocated = ReplaceObjects(holder);
        if (allocated >= limit)
        {
            holder.Result = isVersion ? 1 : 0;
            return isVersion;
        }
        return false;
    }

    private static readonly byte[] s_copy = new byte[2048];

    // Without a check of an exception flag behind the call, LLVM made the copy out of the new array only after the call,
    // as it knew that no other code has the array.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CopyBeforeCollection(ArrayHolder holder, byte value)
    {
        byte* copy = stackalloc byte[2048];
        byte[] source = new byte[2048];
        source[5] = value;
        source[2047] = value;
        Unsafe.CopyBlockUnaligned(ref copy[0], ref source[0], 2048);
        ReplaceObjects(holder);
        Unsafe.CopyBlockUnaligned(ref s_copy[0], ref copy[0], 2048);
    }

    // Frees the objects of the holder and lets other objects take their place.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReplaceObjects(ArrayHolder holder)
    {
        holder.Array = null;
        holder.Object = null;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        int count = 0;
        for (int i = 0; i < 20_000; i++)
        {
            byte[] other = new byte[40 + (i & 15)];
            other.AsSpan().Fill(0x5A);
            count += Opaque(other).Length != 0 ? 1 : 0;
        }
        return count;
    }

    // The objects in front of the ones under test die, so that a compacting collection moves everything behind them.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ArrayHolder CreateHolder(int length)
    {
        for (int i = 0; i < 100; i++)
        {
            Opaque(new byte[100]);
        }
        return new ArrayHolder { Array = new int[length], Object = new Version(1, 2) };
    }

    private static void LoadsBeforeCollection()
    {
        for (int i = 1; i <= 5; i++)
        {
            int length = LengthBeforeCollection(CreateHolder(i * 7), 1);
            Check(length == i * 7, $"length {length} instead of {i * 7}");
            Check(TypeBeforeCollection(CreateHolder(i), 1), "type of the object");

            CopyBeforeCollection(CreateHolder(i), (byte)(i + 40));
            Check(s_copy[5] == i + 40 && s_copy[2047] == i + 40 && s_copy[6] == 0, $"copy {s_copy[5]}, {s_copy[6]}");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BranchOn(byte value)
    {
        if (value == 0)
        {
            Take(1);
        }
        else
        {
            Take(2);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Take(int branch) => s_taken += branch;

    // The value of the first byte is not specified, but the method has to take one of the branches and go on. LLVM
    // replaced the whole method by an unreachable instruction.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadConstantSize()
    {
        byte* buffer = stackalloc byte[256];
        BranchOn(buffer[0]);
        buffer[1] = 42;
        return Opaque((nint)buffer) != 0 ? buffer[1] : 0;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadVariableSize(int size)
    {
        byte* buffer = stackalloc byte[size];
        BranchOn(buffer[0]);
        buffer[1] = 43;
        return Opaque((nint)buffer) != 0 ? buffer[1] : 0;
    }

    private static void UninitializedMemory()
    {
        s_taken = 0;
        int value = ReadConstantSize();
        Check((value == 42) && (s_taken is 1 or 2), $"constant size: {value}, branch {s_taken}");

        s_taken = 0;
        value = ReadVariableSize(Opaque(300));
        Check((value == 43) && (s_taken is 1 or 2), $"variable size: {value}, branch {s_taken}");
    }
}
