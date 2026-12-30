// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// "stackalloc" of a small constant size is part of the frame of the method, except in a loop, where each one is a new
// block of memory. Calls of an interface method in the same method, with objects of different types.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

internal static unsafe partial class Program
{
    private struct StackNode
    {
        public StackNode* Next;
        public int Value;
    }

    // A list of nodes from the iterations of a loop: they must not share memory.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumOfStackList(int count)
    {
        StackNode* first = null;
        for (int i = 0; i < count; i++)
        {
#pragma warning disable CA2014 // Each iteration needs its own memory
            StackNode* node = stackalloc StackNode[1];
#pragma warning restore CA2014
            node->Next = first;
            node->Value = i;
            first = node;
        }
        return SumOf(first);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumOfStackListWithGoto(int count)
    {
        StackNode* first = null;
        int i = 0;
    Next:
        StackNode* node = stackalloc StackNode[1];
        node->Next = first;
        node->Value = i;
        first = node;
        if (++i < count) goto Next;
        return SumOf(first);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumOf(StackNode* node)
    {
        int sum = 0;
        for (; node != null; node = node->Next) sum = sum * 10 + node->Value;
        return sum;
    }

    // The memory is zero again on each call, and only from where it is allocated.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumOfNewMemory(int index, bool allocate)
    {
        if (!allocate) return -1;
        int* memory = stackalloc int[64];
        int sum = 0;
        for (int i = 0; i < 64; i++) sum += memory[i];
        FillStack(memory, index);
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillStack(int* memory, int value) => new Span<int>(memory, 64).Fill(value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlignedAndSeparate(int depth, byte* outer)
    {
        byte* first = stackalloc byte[13];
        byte* second = stackalloc byte[1024];
        first[12] = 1;
        second[1023] = 2;
        bool isRight = ((nuint)first % 8 == 0) && ((nuint)second % 8 == 0) && (first[12] == 1) && (second[1023] == 2) && (first != outer);
        return isRight && (depth == 0 || IsAlignedAndSeparate(depth - 1, first)) && (first[12] == 1) && (second[1023] == 2);
    }

    // Both loops call the same interface methods, but with enumerators of different types.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumOfTwo(IEnumerable<int> first, IEnumerable<int> second)
    {
        int sum = 0;
        foreach (int value in first) sum += value;
        foreach (int value in second) sum += value * 100;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DirtyStack()
    {
        byte* memory = stackalloc byte[8192];
        new Span<byte>(memory, 8192).Fill(0xCD);
        return memory[Environment.TickCount & 8191];
    }

    // Two blocks of a size only known at run time: zero, aligned, and separate.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool AreNewVariableBlocks(int size)
    {
        byte* first = stackalloc byte[size];
        byte* second = stackalloc byte[size];
        if (size == 0)
        {
            return (first == null) && (second == null);
        }
        if (((nuint)first % 8 != 0) || ((nuint)second % 8 != 0) || !IsFilledWith(first, size, 0) || !IsFilledWith(second, size, 0))
        {
            return false;
        }
        new Span<byte>(first, size).Fill(1);
        new Span<byte>(second, size).Fill(2);
        return IsFilledWith(first, size, 1) && IsFilledWith(second, size, 2);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsFilledWith(byte* memory, int size, byte value) => new ReadOnlySpan<byte>(memory, size).IndexOfAnyExcept(value) < 0;

    // Each iteration of a loop gets new zeroed memory of a variable size.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool AreNewBlocksInLoop(int size, int count)
    {
        byte* previous = null;
        for (int i = 1; i <= count; i++)
        {
#pragma warning disable CA2014 // Each iteration needs its own memory
            byte* memory = stackalloc byte[size];
#pragma warning restore CA2014
            if (!IsFilledWith(memory, size, 0) || ((previous != null) && !IsFilledWith(previous, size, (byte)(i - 1))))
            {
                return false;
            }
            new Span<byte>(memory, size).Fill((byte)i);
            previous = memory;
        }
        return true;
    }

    private static void StackAllocations()
    {
        foreach (int size in new[] { 0, 1, 15, 16, 17, 255, 256, 257, 5000 })
        {
            DirtyStack();
            Check(AreNewVariableBlocks(size), $"stackalloc of a variable size of {size}");
            DirtyStack();
            Check(AreNewBlocksInLoop(size, 3), $"stackalloc of a variable size of {size} in a loop");
        }
        Check(SumOfStackList(5) == 43210, "stackalloc in a loop");
        Check(SumOfStackListWithGoto(5) == 43210, "stackalloc in a loop with goto");
        Check((SumOfNewMemory(7, true) == 0) && (SumOfNewMemory(8, false) == -1) && (SumOfNewMemory(9, true) == 0), "zeroed stackalloc");
        Check(IsAlignedAndSeparate(3, null), "stackalloc in a recursive method");

        int[] array = [1, 2, 3];
        List<int> list = [1, 2];
        for (int i = 0; i < 3; i++)
        {
            Check(SumOfTwo(array, list) == 306, "enumerators of two types");
            Check(SumOfTwo(list, new HashSet<int>(array)) == 603, "enumerators of two other types");
        }
    }
}
