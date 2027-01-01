// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// A loop that moves references stores them to the shadow stack only on the paths that can start a GC. What could go
// wrong: a path misses a store, so that the GC frees an object that is still used, or stores the value of another
// iteration. So these loops take the last reference to an object out of memory, collect on some of the iterations, and
// then look at the object. A collection makes new objects in the free space, which changes the value of a lost object.

using System;
using System.Runtime.CompilerServices;
using System.Threading;

#if LOOP_SPILLS_MAIN
internal static unsafe class Program
{
    private static int s_failures;

    private static int Main()
    {
        LoopSpills();
        Console.WriteLine(s_failures == 0 ? "PASSED" : $"{s_failures} checks FAILED");
        return s_failures == 0 ? 100 : 1;
    }

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            s_failures++;
            Console.WriteLine($"FAILED: {what}");
        }
    }
#else
internal static unsafe partial class Program
{
#endif
    private sealed class SpilledNode
    {
        public int Value;
        public SpilledNode Next;
        public int Check;
    }

    private struct SpilledPair
    {
        public SpilledNode First;
        public SpilledNode Second;
    }

    private const int SpillCount = 256;
    private static SpilledNode[] s_spillGarbage = new SpilledNode[64];
    private static volatile int s_spillSink;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SpilledNode NewNode(int value) => new SpilledNode { Value = value, Check = ~value };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SpilledNode[] NewNodes(int count = SpillCount)
    {
        SpilledNode[] nodes = new SpilledNode[count];
        for (int i = 0; i < nodes.Length; i++)
        {
            nodes[i] = NewNode(i);
        }
        return nodes;
    }

    // Collects, and fills the free space with other objects.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CollectSpills()
    {
        GC.Collect();
        for (int i = 0; i < 2048; i++)
        {
            s_spillGarbage[i % s_spillGarbage.Length] = NewNode(-i - 1000);
        }
    }

    private static bool Is(SpilledNode node, int value) => node.Value == value && node.Check == ~value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OneReference(SpilledNode[] nodes, int mask)
    {
        int wrong = 0;
        for (int i = 0; i < nodes.Length; i++)
        {
            SpilledNode node = nodes[i];
            nodes[i] = null;
            if ((i & mask) == mask)
            {
                CollectSpills();
            }
            wrong += Is(node, i) ? 0 : 1;
        }
        return wrong;
    }

    // The value of the iteration before is used too.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int PreviousReference(SpilledNode[] nodes, int mask)
    {
        int wrong = 0;
        SpilledNode previous = NewNode(-1);
        for (int i = 0; i < nodes.Length; i++)
        {
            SpilledNode node = nodes[i];
            nodes[i] = null;
            if ((i & mask) == mask)
            {
                CollectSpills();
            }
            wrong += Is(node, i) && Is(previous, i - 1) ? 0 : 1;
            previous = node;
        }
        return wrong + (Is(previous, nodes.Length - 1) ? 0 : 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SwappedReferences(SpilledNode[] nodes, int mask)
    {
        int wrong = 0;
        SpilledNode even = nodes[0];
        SpilledNode odd = nodes[1];
        nodes[0] = null;
        nodes[1] = null;
        for (int i = 2; i < nodes.Length; i++)
        {
            if ((i & mask) == 0)
            {
                CollectSpills();
            }
            (even, odd) = (odd, even);
            wrong += Is(even, 1 - (i & 1)) && Is(odd, i & 1) ? 0 : 1;
        }
        return wrong;
    }

    // Only some iterations set the value, and only some others collect.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SometimesSet(SpilledNode[] nodes, int setMask, int collectMask)
    {
        int wrong = 0;
        int expected = 0;
        SpilledNode node = nodes[0];
        nodes[0] = null;
        for (int i = 1; i < nodes.Length; i++)
        {
            if ((i & setMask) == 0)
            {
                wrong += Is(node, expected) ? 0 : 1;
                node = nodes[i];
                nodes[i] = null;
                expected = i;
            }
            if ((i & collectMask) == collectMask)
            {
                CollectSpills();
            }
        }
        return wrong + (Is(node, expected) ? 0 : 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int NestedLoops(SpilledNode[] nodes, int inner, int mask)
    {
        int wrong = 0;
        int count = 0;
        for (int i = 0; i + inner < nodes.Length; i += inner + 1)
        {
            SpilledNode outer = nodes[i];
            nodes[i] = null;
            for (int j = 1; j <= inner; j++)
            {
                SpilledNode node = nodes[i + j];
                nodes[i + j] = null;
                if ((++count & mask) == mask)
                {
                    CollectSpills();
                }
                wrong += Is(node, i + j) ? 0 : 1;
            }
            wrong += Is(outer, i) ? 0 : 1;
        }
        return wrong;
    }

    // Two calls on rare paths, one after the other, with a new value in between on some iterations.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int TwoCollections(SpilledNode[] nodes, int mask)
    {
        int wrong = 0;
        for (int i = 0; i + 1 < nodes.Length; i += 2)
        {
            SpilledNode node = nodes[i];
            nodes[i] = null;
            int expected = i;
            if ((i & mask) == 0)
            {
                CollectSpills();
            }
            if ((i & 4) != 0)
            {
                wrong += Is(node, expected) ? 0 : 1;
                node = nodes[i + 1];
                nodes[i + 1] = null;
                expected = i + 1;
            }
            if ((i & (mask >> 1)) == 4)
            {
                CollectSpills();
            }
            wrong += Is(node, expected) ? 0 : 1;
        }
        return wrong;
    }

    // Only the reference to a field keeps the object.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FieldReference(SpilledNode[] nodes, int mask)
    {
        int wrong = 0;
        for (int i = 0; i < nodes.Length; i++)
        {
            ref int check = ref nodes[i].Check;
            nodes[i] = null;
            if ((i & mask) == mask)
            {
                CollectSpills();
            }
            wrong += check == ~i ? 0 : 1;
        }
        return wrong;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StructOfReferences(SpilledPair[] pairs, int mask)
    {
        int wrong = 0;
        for (int i = 0; i < pairs.Length; i++)
        {
            SpilledPair pair = pairs[i];
            pairs[i] = default;
            if ((i & mask) == mask)
            {
                CollectSpills();
            }
            wrong += Is(pair.First, 2 * i) && Is(pair.Second, 2 * i + 1) ? 0 : 1;
        }
        return wrong;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LinkedList(SpilledNode node, int mask)
    {
        int wrong = 0;
        int i = 0;
        while (node != null)
        {
            if ((i & mask) == mask)
            {
                CollectSpills();
            }
            wrong += Is(node, i++) ? 0 : 1;
            SpilledNode next = node.Next;
            node.Next = null;
            node = next;
        }
        return wrong + (i == SpillCount ? 0 : 1);
    }

    // The jump into the loop gives it two entries.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoopWithTwoEntries(SpilledNode[] nodes, int mask, bool second)
    {
        int wrong = 0;
        int i = 0;
        SpilledNode node = nodes[0];
        nodes[0] = null;
        if (second)
        {
            goto Collect;
        }
    Next:
        wrong += Is(node, i) ? 0 : 1;
        if (++i == nodes.Length)
        {
            return wrong;
        }
        node = nodes[i];
        nodes[i] = null;
        if ((i & mask) != mask)
        {
            goto Next;
        }
    Collect:
        CollectSpills();
        goto Next;
    }

    // Another thread collects, so that the polls of the loop suspend it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReferencesAtPolls(SpilledNode[] nodes, int rounds)
    {
        int wrong = 0;
        for (int i = 0; i < rounds; i++)
        {
            int index = i & (SpillCount - 1);
            SpilledNode node = nodes[index];
            nodes[index] = null;
            for (int j = 0; j < (i & 15); j++)
            {
                s_spillSink = j;
            }
            wrong += Is(node, index) ? 0 : 1;
            nodes[index] = node;
        }
        return wrong;
    }

    private static void ReferencesAtPolls()
    {
        bool stop = false;
        Thread thread = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                CollectSpills();
            }
        });
        thread.Start();
        int wrong = ReferencesAtPolls(NewNodes(), 2_000_000);
        Volatile.Write(ref stop, true);
        thread.Join();
        Check(wrong == 0, $"References at polls: {wrong} wrong");
    }

    private static void LoopSpills()
    {
        foreach (int mask in new[] { 1, 15, 63 })
        {
            int wrong = OneReference(NewNodes(), mask);
            Check(wrong == 0, $"One reference, {mask}: {wrong} wrong");
            wrong = PreviousReference(NewNodes(), mask);
            Check(wrong == 0, $"Previous reference, {mask}: {wrong} wrong");
            wrong = SwappedReferences(NewNodes(), mask);
            Check(wrong == 0, $"Swapped references, {mask}: {wrong} wrong");
            wrong = SometimesSet(NewNodes(), 7, mask) + SometimesSet(NewNodes(), 31, mask);
            Check(wrong == 0, $"Sometimes set, {mask}: {wrong} wrong");
            wrong = NestedLoops(NewNodes(), 7, mask);
            Check(wrong == 0, $"Nested loops, {mask}: {wrong} wrong");
            wrong = TwoCollections(NewNodes(), mask);
            Check(wrong == 0, $"Two collections, {mask}: {wrong} wrong");
            wrong = FieldReference(NewNodes(), mask);
            Check(wrong == 0, $"Field reference, {mask}: {wrong} wrong");
            wrong = LoopWithTwoEntries(NewNodes(), mask, second: false) + LoopWithTwoEntries(NewNodes(), mask, second: true);
            Check(wrong == 0, $"Loop with two entries, {mask}: {wrong} wrong");

            SpilledPair[] pairs = new SpilledPair[SpillCount / 2];
            for (int i = 0; i < pairs.Length; i++)
            {
                pairs[i] = new SpilledPair { First = NewNode(2 * i), Second = NewNode(2 * i + 1) };
            }
            wrong = StructOfReferences(pairs, mask);
            Check(wrong == 0, $"Struct of references, {mask}: {wrong} wrong");

            wrong = LinkedList(NewList(), mask);
            Check(wrong == 0, $"Linked list, {mask}: {wrong} wrong");
        }
        if (!OperatingSystem.IsWasi() && !OperatingSystem.IsBrowser())
        {
            ReferencesAtPolls();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SpilledNode NewList()
    {
        SpilledNode head = null;
        for (int i = SpillCount - 1; i >= 0; i--)
        {
            SpilledNode node = NewNode(i);
            node.Next = head;
            head = node;
        }
        return head;
    }
}
