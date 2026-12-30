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

    private static void StackAllocations()
    {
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
