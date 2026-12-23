// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// "splitEarlyExits" moves the code behind the early exits of a method that calls itself more than once into a
// function of its own, and passes what the tests at the start read from memory as extra parameters. What could go
// wrong: an exit returns the wrong value, the moved code reads memory again instead of using the value that the test
// read, an argument or a return value gets lost or is extended wrongly, a reference is not reported to the GC, a
// guaranteed tail call takes stack space, or a frame is missing from a stack trace. The methods under test are not
// marked NoInlining, because such methods are not split.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using LlvmCodegenIL;

internal static partial class Program
{
    private sealed class TreeNode
    {
        public TreeNode Left;
        public TreeNode Right;
        public int Value;
    }

    // A tree of "count" nodes with an irregular shape and the values -50 to 50.
    private static TreeNode BuildTree(int count, ref uint seed)
    {
        if (count == 0)
        {
            return null;
        }

        seed = (seed * 1103515245) + 12345;
        int left = (int)((seed >> 16) % (uint)count);
        var node = new TreeNode { Value = (int)((seed >> 8) % 101) - 50 };
        node.Left = BuildTree(left, ref seed);
        node.Right = BuildTree(count - 1 - left, ref seed);
        return node;
    }

    private static TreeNode BuildTree(int count)
    {
        uint seed = 7;
        return BuildTree(count, ref seed);
    }

    // The nodes of a tree, every node before its children.
    private static List<TreeNode> Nodes(TreeNode root)
    {
        var nodes = new List<TreeNode>();
        if (root != null)
        {
            nodes.Add(root);
        }

        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Left != null)
            {
                nodes.Add(nodes[i].Left);
            }

            if (nodes[i].Right != null)
            {
                nodes.Add(nodes[i].Right);
            }
        }

        return nodes;
    }

    // Computes what a recursive method over a tree computes, without recursion.
    private static T Fold<T>(TreeNode root, T empty, Func<TreeNode, T, T, T> combine)
    {
        List<TreeNode> nodes = Nodes(root);
        var results = new Dictionary<TreeNode, T>();
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            TreeNode node = nodes[i];
            results[node] = combine(node,
                (node.Left != null) ? results[node.Left] : empty,
                (node.Right != null) ? results[node.Right] : empty);
        }

        return (root != null) ? results[root] : empty;
    }

    private static void EarlyExits()
    {
        TreeNode tree = BuildTree(500);
        ReturnedPrimitives(tree);
        ReturnedStructs(tree);
        ReturnedReferencesAndVoid(tree);
        MemoryExits(tree);
        ValuesReadByTests();
        SharedReturns(tree);
        ThrowingTests();
        Parameters(tree);
        KindsOfMethods(tree);
        LoopsAndMutualRecursion(tree);
        DeepTree();
        AllocatingRecursion();
    }

    private static int SumInt(TreeNode node)
    {
        if (node == null)
        {
            return 0;
        }

        return node.Value + SumInt(node.Left) + SumInt(node.Right);
    }

    // Exits with an argument.
    private static long SumLong(TreeNode node, long empty)
    {
        if (node == null)
        {
            return empty;
        }

        return SumLong(node.Left, empty) + (3 * SumLong(node.Right, empty)) + node.Value;
    }

    // Exits with a value computed from an argument.
    private static double SumDouble(TreeNode node, double scale)
    {
        if (node == null)
        {
            return (scale * 0.5) + 1;
        }

        return (SumDouble(node.Left, scale) * 0.25) + (SumDouble(node.Right, scale) * 0.5) + node.Value;
    }

    private static bool AllAbove(TreeNode node, int limit)
    {
        if (node == null)
        {
            return true;
        }

        bool left = AllAbove(node.Left, limit);
        bool right = AllAbove(node.Right, limit);
        return left && right && (node.Value > limit);
    }

    private static sbyte SumSByte(TreeNode node, sbyte empty)
    {
        if (node == null)
        {
            return empty;
        }

        return (sbyte)(SumSByte(node.Left, empty) + SumSByte(node.Right, empty) + node.Value);
    }

    private static byte SumByte(TreeNode node)
    {
        if (node == null)
        {
            return 200;
        }

        return (byte)(SumByte(node.Left) + SumByte(node.Right) + node.Value);
    }

    private static short SumShort(TreeNode node, short empty)
    {
        if (node == null)
        {
            return empty;
        }

        return (short)(SumShort(node.Left, empty) + SumShort(node.Right, empty) + node.Value);
    }

    private static void ReturnedPrimitives(TreeNode tree)
    {
        int sum = 0;
        foreach (TreeNode node in Nodes(tree))
        {
            sum += node.Value;
        }

        Check(SumInt(tree) == sum, $"int: {SumInt(tree)}, expected {sum}");
        Check(SumInt(Opaque<TreeNode>(null)) == 0, "int of the empty tree");

        long longExpected = Fold(tree, -7L, (n, l, r) => l + (3 * r) + n.Value);
        long longActual = SumLong(tree, Opaque(-7L));
        Check(longActual == longExpected, $"long: {longActual}, expected {longExpected}");

        double doubleExpected = Fold(tree, -1.0, (n, l, r) => (l * 0.25) + (r * 0.5) + n.Value);
        double doubleActual = SumDouble(tree, Opaque(-4.0));
        Check(doubleActual == doubleExpected, $"double: {doubleActual}, expected {doubleExpected}");

        Check(AllAbove(tree, Opaque(-51)), "bool: all values are above -51");
        Check(!AllAbove(tree, Opaque(-40)), "bool: not all values are above -40");

        sbyte sbyteExpected = Fold(tree, (sbyte)-3, (n, l, r) => (sbyte)(l + r + n.Value));
        sbyte sbyteActual = SumSByte(tree, Opaque((sbyte)-3));
        Check(sbyteActual == sbyteExpected, $"sbyte: {sbyteActual}, expected {sbyteExpected}");
        Check(SumSByte(Opaque<TreeNode>(null), Opaque((sbyte)-100)) == -100, "negative sbyte exit");

        byte byteExpected = Fold(tree, (byte)200, (n, l, r) => (byte)(l + r + n.Value));
        byte byteActual = SumByte(tree);
        Check(byteActual == byteExpected, $"byte: {byteActual}, expected {byteExpected}");

        short shortExpected = Fold(tree, (short)-1000, (n, l, r) => (short)(l + r + n.Value));
        short shortActual = SumShort(tree, Opaque((short)-1000));
        Check(shortActual == shortExpected, $"short: {shortActual}, expected {shortExpected}");
        Check(SumShort(Opaque<TreeNode>(null), Opaque((short)-30000)) == -30000, "negative short exit");
    }

    private record struct OneField(long Sum);

    private record struct TwoFields(int Count, int Sum);

    private record struct FourFields(long Count, long Sum, long Minimum, long Maximum);

    private static OneField SumOneField(TreeNode node)
    {
        if (node == null)
        {
            return new OneField(1);
        }

        OneField left = SumOneField(node.Left);
        OneField right = SumOneField(node.Right);
        return new OneField(left.Sum + right.Sum + node.Value);
    }

    private static TwoFields SumTwoFields(TreeNode node)
    {
        if (node == null)
        {
            return default;
        }

        TwoFields left = SumTwoFields(node.Left);
        TwoFields right = SumTwoFields(node.Right);
        return new TwoFields(left.Count + right.Count + 1, left.Sum + right.Sum + node.Value);
    }

    private static FourFields SumFourFields(TreeNode node, long limit)
    {
        if (node == null)
        {
            return new FourFields(0, 0, limit, -limit);
        }

        FourFields left = SumFourFields(node.Left, limit);
        FourFields right = SumFourFields(node.Right, limit);
        return new FourFields(
            left.Count + right.Count + 1,
            left.Sum + right.Sum + node.Value,
            Math.Min(node.Value, Math.Min(left.Minimum, right.Minimum)),
            Math.Max(node.Value, Math.Max(left.Maximum, right.Maximum)));
    }

    private static void ReturnedStructs(TreeNode tree)
    {
        OneField one = SumOneField(tree);
        OneField oneExpected = Fold(tree, new OneField(1), (n, l, r) => new OneField(l.Sum + r.Sum + n.Value));
        Check(one == oneExpected, $"struct of one field: {one}, expected {oneExpected}");

        List<TreeNode> nodes = Nodes(tree);
        long sum = 0;
        long minimum = 1000;
        long maximum = -1000;
        foreach (TreeNode node in nodes)
        {
            sum += node.Value;
            minimum = Math.Min(minimum, node.Value);
            maximum = Math.Max(maximum, node.Value);
        }

        TwoFields two = SumTwoFields(tree);
        Check(two == new TwoFields(nodes.Count, (int)sum), $"struct of two fields: {two}");

        FourFields four = SumFourFields(tree, Opaque(1000L));
        Check(four == new FourFields(nodes.Count, sum, minimum, maximum), $"large struct: {four}");

        FourFields empty = SumFourFields(Opaque<TreeNode>(null), Opaque(5L));
        Check(empty == new FourFields(0, 0, 5, -5), $"large struct of the exit: {empty}");
    }

    private static TreeNode MaximumNode(TreeNode node)
    {
        if (node == null)
        {
            return null;
        }

        TreeNode left = MaximumNode(node.Left);
        TreeNode right = MaximumNode(node.Right);
        TreeNode best = node;
        if ((left != null) && (left.Value > best.Value))
        {
            best = left;
        }

        if ((right != null) && (right.Value > best.Value))
        {
            best = right;
        }

        return best;
    }

    private static int s_visitSum;

    private static void Visit(TreeNode node, int depth)
    {
        if (node == null)
        {
            return;
        }

        s_visitSum += node.Value * depth;
        Visit(node.Left, depth + 1);
        Visit(node.Right, depth + 1);
    }

    private static void ReturnedReferencesAndVoid(TreeNode tree)
    {
        int maximum = int.MinValue;
        foreach (TreeNode node in Nodes(tree))
        {
            maximum = Math.Max(maximum, node.Value);
        }

        TreeNode best = MaximumNode(tree);
        Check(best.Value == maximum, $"reference: node with value {best.Value}, expected {maximum}");
        Check(MaximumNode(Opaque<TreeNode>(null)) == null, "null reference of the exit");

        var depths = new Dictionary<TreeNode, int> { [tree] = 1 };
        int expected = 0;
        foreach (TreeNode node in Nodes(tree))
        {
            int depth = depths[node];
            expected += node.Value * depth;
            if (node.Left != null)
            {
                depths[node.Left] = depth + 1;
            }

            if (node.Right != null)
            {
                depths[node.Right] = depth + 1;
            }
        }

        s_visitSum = 0;
        Visit(tree, Opaque(1));
        Check(s_visitSum == expected, $"void: {s_visitSum}, expected {expected}");
    }

    private sealed class Limits
    {
        public int Fallback;
    }

    private static int s_emptyValue;

    private static int ExitWithField(TreeNode node, Limits limits)
    {
        if (node == null)
        {
            return limits.Fallback;
        }

        return ExitWithField(node.Left, limits) + ExitWithField(node.Right, limits) + node.Value;
    }

    private static int ExitWithStatic(TreeNode node)
    {
        if (node == null)
        {
            return s_emptyValue;
        }

        return ExitWithStatic(node.Left) + ExitWithStatic(node.Right) + node.Value;
    }

    // The values are a tree in an array: the children of element "i" are "2i + 1" and "2i + 2".
    private static int ExitWithLength(int[] values, int index)
    {
        if (index >= values.Length)
        {
            return values.Length;
        }

        return ExitWithLength(values, (2 * index) + 1) + ExitWithLength(values, (2 * index) + 2) + values[index];
    }

    private static void MemoryExits(TreeNode tree)
    {
        int count = Nodes(tree).Count;
        int sum = SumInt(tree);

        // A binary tree has one empty child more than it has nodes.
        int fromField = ExitWithField(tree, Opaque(new Limits { Fallback = -9 }));
        Check(fromField == sum - (9 * (count + 1)), $"exit with a field: {fromField}");

        s_emptyValue = Opaque(11);
        int fromStatic = ExitWithStatic(tree);
        Check(fromStatic == sum + (11 * (count + 1)), $"exit with a static: {fromStatic}");

        int[] values = new int[100];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = i;
        }

        int fromLength = ExitWithLength(values, Opaque(0));
        Check(fromLength == (99 * 100 / 2) + (100 * 101), $"exit with an array length: {fromLength}");
    }

    // The tests read "Value", which changes before the value is used.
    private static int ChangedField(TreeNode node)
    {
        if (node == null)
        {
            return 0;
        }

        int value = node.Value;
        if (value == 1000)
        {
            return -1;
        }

        node.Value = value + 2000;
        int left = ChangedField(node.Left);
        int right = ChangedField(node.Right);
        return value + node.Value + left + right;
    }

    private static int s_generation;

    private static long ChangedStatic(TreeNode node)
    {
        if (node == null)
        {
            return 0;
        }

        int generation = s_generation;
        if (generation < 0)
        {
            return -1;
        }

        s_generation = generation + 1;
        long left = ChangedStatic(node.Left);
        long right = ChangedStatic(node.Right);
        return generation + left + right;
    }

    private static int ChangedElement(int[] values, int index)
    {
        if (index >= values.Length)
        {
            return 0;
        }

        int value = values[index];
        if (value < 0)
        {
            return value;
        }

        values[index] = -1;
        int left = ChangedElement(values, (2 * index) + 1);
        int right = ChangedElement(values, (2 * index) + 2);

        // The element is already negative, so this exits.
        int again = ChangedElement(values, index);
        return value + left + right + again;
    }

    // The recursive calls run while the child that the test read is detached from the node.
    private static int ChangedReference(TreeNode node)
    {
        if (node == null)
        {
            return 0;
        }

        TreeNode left = node.Left;
        if (left == null)
        {
            return node.Value;
        }

        node.Left = null;
        int detached = ChangedReference(node);
        int sum = ChangedReference(left);
        node.Left = left;
        return detached + sum + ChangedReference(node.Right);
    }

    private static void ValuesReadByTests()
    {
        TreeNode tree = BuildTree(300);
        int count = Nodes(tree).Count;
        int sum = SumInt(tree);
        int expected = (2 * sum) + (2000 * count);
        int actual = ChangedField(tree);
        Check(actual == expected, $"field changed after the test: {actual}, expected {expected}");

        s_generation = Opaque(5);
        long fromStatic = ChangedStatic(tree);
        long staticExpected = (5L * count) + ((long)count * (count - 1) / 2);
        Check(fromStatic == staticExpected, $"static changed by the calls: {fromStatic}, expected {staticExpected}");

        int[] values = new int[63];
        Array.Fill(values, 10);
        int fromElements = ChangedElement(values, Opaque(0));
        Check(fromElements == 63 * 9, $"element changed after the test: {fromElements}");

        // A node without a left child does not visit its right child.
        tree = BuildTree(100);
        int referenceExpected = Fold(tree, 0, (n, l, r) => (n.Left == null) ? n.Value : n.Value + l + r);
        int fromReference = ChangedReference(tree);
        Check(fromReference == referenceExpected,
              $"reference changed after the test: {fromReference}, expected {referenceExpected}");
    }

    private static int SeveralTests(TreeNode node, int small, int leaf)
    {
        int result;
        if (node == null)
        {
            result = -1;
        }
        else if (node.Value < small)
        {
            result = node.Value * 2;
        }
        else if ((node.Left == null) && (node.Right == null))
        {
            result = leaf;
        }
        else
        {
            result = SeveralTests(node.Left, small, leaf) + (2 * SeveralTests(node.Right, small, leaf));
        }

        return result;
    }

    private static void SharedReturns(TreeNode tree)
    {
        foreach (int small in new[] { -100, -30, 0, 100 })
        {
            var expected = new Dictionary<TreeNode, int>();
            List<TreeNode> nodes = Nodes(tree);
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                TreeNode node = nodes[i];
                expected[node] =
                    (node.Value < small) ? node.Value * 2 :
                    ((node.Left == null) && (node.Right == null)) ? 77 :
                    ((node.Left != null) ? expected[node.Left] : -1) + (2 * ((node.Right != null) ? expected[node.Right] : -1));
            }

            int actual = SeveralTests(tree, small, Opaque(77));
            Check(actual == expected[tree], $"shared return, limit {small}: {actual}, expected {expected[tree]}");
        }
    }

    private sealed class Link
    {
        public Link Next;
        public Link Other;
        public int Value;
    }

    // A list of "length" links with the value 1, followed by "last". The other child of every link ends at once.
    private static Link BuildLinks(int length, Link last)
    {
        var end = new Link();
        Link head = last;
        for (int i = 0; i < length; i++)
        {
            head = new Link { Value = 1, Next = head, Other = end };
        }

        return head;
    }

    private static int CountWithArgumentCheck(Link link)
    {
        if (link == null)
        {
            throw new ArgumentNullException(nameof(link));
        }

        if (link.Value == 0)
        {
            return 0;
        }

        int next = CountWithArgumentCheck(link.Next);
        int other = CountWithArgumentCheck(link.Other);
        return next + other + 1;
    }

    private static int CountWithNullDereference(Link link)
    {
        if (link.Value == 0)
        {
            return 0;
        }

        int next = CountWithNullDereference(link.Next);
        int other = CountWithNullDereference(link.Other);
        return next + other + 1;
    }

    private static int CountElements(int[] values, int index, int end)
    {
        if (values[index] == 0)
        {
            return 0;
        }

        int next = CountElements(values, index + 1, end);
        int other = CountElements(values, end, end);
        return next + other + 1;
    }

    private static bool IsFrameOf(string line, string method) =>
        line.Contains("at Program." + method + "(") || line.Contains("at Program." + method + "[") ||
        line.Contains("at Program." + method + "<");

    // Counts the frames of "method", which have to be together. The one of "caller" has to follow them.
    private static int CountFrames(Exception exception, Type type, string method, string caller)
    {
        Check(exception?.GetType() == type, $"exception of {method}: {exception?.GetType()}, expected {type}");

        string[] trace = (exception?.StackTrace ?? "").Split('\n');
        int first = Array.FindIndex(trace, line => IsFrameOf(line, method) || IsFrameOf(line, caller));
        int count = 0;
        while ((first >= 0) && (first + count < trace.Length) && IsFrameOf(trace[first + count], method))
        {
            count++;
        }

        Check((first >= 0) && (first + count < trace.Length) && IsFrameOf(trace[first + count], caller),
              $"{caller} after the frames of {method}: {exception?.StackTrace}");
        return count;
    }

    private static void CheckTrace(Exception exception, Type type, string method, int frames, string caller)
    {
        int count = CountFrames(exception, type, method, caller);
        Check(count == frames, $"{count} frames of {method}, expected {frames}: {exception?.StackTrace}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception CatchArgumentCheck(Link links)
    {
        try
        {
            CountWithArgumentCheck(links);
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception CatchNullDereference(Link links)
    {
        try
        {
            CountWithNullDereference(links);
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception CatchIndexOutOfRange(int[] values, int end)
    {
        try
        {
            CountElements(values, 0, end);
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    private static void ThrowingTests()
    {
        const int Length = 5;
        Link complete = BuildLinks(Length, new Link());
        Check(CountWithArgumentCheck(complete) == Length, "count with an argument check");
        Check(CountWithNullDereference(complete) == Length, "count with a null dereference");

        Link broken = BuildLinks(Length, null);
        CheckTrace(CatchArgumentCheck(broken), typeof(ArgumentNullException), nameof(CountWithArgumentCheck),
                   Length + 1, nameof(CatchArgumentCheck));
        CheckTrace(CatchNullDereference(broken), typeof(NullReferenceException), nameof(CountWithNullDereference),
                   Length + 1, nameof(CatchNullDereference));
        CheckTrace(CatchArgumentCheck(Opaque<Link>(null)), typeof(ArgumentNullException),
                   nameof(CountWithArgumentCheck), 1, nameof(CatchArgumentCheck));

        int[] values = { 1, 1, 1, 1, 0 };
        Check(CountElements(values, 0, 4) == 4, "count of the elements");
        // The JIT may inline the first call, which then has no frame.
        int[] unterminated = { 1, 1, 1, 1, 1 };
        int firstFrame = CountFrames(CatchIndexOutOfRange(new int[0], 0), typeof(IndexOutOfRangeException),
                                     nameof(CountElements), nameof(CatchIndexOutOfRange));
        CheckTrace(CatchIndexOutOfRange(unterminated, Opaque(5)), typeof(IndexOutOfRangeException),
                   nameof(CountElements), 5 + firstFrame, nameof(CatchIndexOutOfRange));
    }

    private static long ManyParameters(
        TreeNode node, sbyte a, short b, byte c, ushort d, int e, long f, double g, char h, int i)
    {
        if (node == null)
        {
            return a + b + c + d + e + f + (long)g + h + i;
        }

        long left = ManyParameters(node.Left, a, b, c, d, e, f, g, h, i);
        long right = ManyParameters(node.Right, a, b, c, d, e, f, g, h, i);
        return left - right + node.Value + a;
    }

    private static int SmallParameters(TreeNode node, sbyte a, short b)
    {
        if (node == null)
        {
            return a + b;
        }

        int left = SmallParameters(node.Left, (sbyte)(a - 1), b);
        int right = SmallParameters(node.Right, a, (short)(b - 300));
        return left + right + a + b;
    }

    private sealed class Tags
    {
        public sbyte Negative;
        public short Wide;
        public bool Enabled;
    }

    // The tests read small values from memory, which the code behind them uses.
    private static int SmallFields(TreeNode node, Tags tags)
    {
        if (node == null)
        {
            return 0;
        }

        sbyte negative = tags.Negative;
        if (negative >= 0)
        {
            return 1;
        }

        short wide = tags.Wide;
        if (wide >= 0)
        {
            return 2;
        }

        if (!tags.Enabled)
        {
            return 3;
        }

        return SmallFields(node.Left, tags) + SmallFields(node.Right, tags) + negative + wide;
    }

    private static void Parameters(TreeNode tree)
    {
        const long Exit = -5 + -600 + 250 + 60000 - 7 + (1L << 40) - 2 + 'x' - 9;
        long expected = Fold(tree, Exit, (n, l, r) => l - r + n.Value - 5);
        long actual = ManyParameters(tree, Opaque((sbyte)-5), -600, 250, 60000, -7, 1L << 40, -2.5, 'x', -9);
        Check(actual == expected, $"many parameters: {actual}, expected {expected}");

        int smallExpected = 0;
        var pending = new Stack<(TreeNode Node, sbyte A, short B)>();
        pending.Push((tree, -3, -1000));
        while (pending.Count > 0)
        {
            (TreeNode node, sbyte a, short b) = pending.Pop();
            smallExpected += a + b;
            if (node != null)
            {
                pending.Push((node.Left, (sbyte)(a - 1), b));
                pending.Push((node.Right, a, (short)(b - 300)));
            }
        }

        int smallActual = SmallParameters(tree, Opaque((sbyte)-3), Opaque((short)-1000));
        Check(smallActual == smallExpected, $"small parameters: {smallActual}, expected {smallExpected}");

        var tags = Opaque(new Tags { Negative = -2, Wide = -300, Enabled = true });
        int fields = SmallFields(tree, tags);
        Check(fields == -302 * Nodes(tree).Count, $"small values read by the tests: {fields}");
        tags.Enabled = false;
        Check(SmallFields(tree, tags) == 3, "exit of the last test");
    }

    private sealed class GenericNode<T>
    {
        public GenericNode<T> Left;
        public GenericNode<T> Right;
        public T Item;
    }

    private static GenericNode<T> BuildGeneric<T>(TreeNode node, Func<int, T> convert) =>
        (node == null) ? null : new GenericNode<T>
        {
            Item = convert(node.Value),
            Left = BuildGeneric(node.Left, convert),
            Right = BuildGeneric(node.Right, convert)
        };

    private static int CountItems<T>(GenericNode<T> node, T item) where T : IEquatable<T>
    {
        if (node == null)
        {
            return 0;
        }

        int left = CountItems(node.Left, item);
        int right = CountItems(node.Right, item);
        return left + right + (node.Item.Equals(item) ? 1 : 0);
    }

    private sealed class Weighted
    {
        private readonly int _weight;

        public Weighted(int weight) => _weight = weight;

        public int Sum(TreeNode node)
        {
            if (node == null)
            {
                return _weight;
            }

            return Sum(node.Left) + Sum(node.Right) + node.Value;
        }
    }

    private abstract class Summer
    {
        public abstract int Sum(TreeNode node);
    }

    private sealed class PlainSummer : Summer
    {
        public override int Sum(TreeNode node)
        {
            if (node == null)
            {
                return 0;
            }

            return Sum(node.Left) + Sum(node.Right) + node.Value;
        }
    }

    private sealed class NegatingSummer : Summer
    {
        public override int Sum(TreeNode node)
        {
            if (node == null)
            {
                return 0;
            }

            return Sum(node.Left) + Sum(node.Right) - node.Value;
        }
    }

    private static void KindsOfMethods(TreeNode tree)
    {
        int zeros = 0;
        foreach (TreeNode node in Nodes(tree))
        {
            zeros += (node.Value % 10 == 0) ? 1 : 0;
        }

        GenericNode<string> strings = BuildGeneric(tree, v => (v % 10 == 0) ? "ten" : "other");
        int stringCount = CountItems(strings, Opaque("ten"));
        Check(stringCount == zeros, $"generic over a reference type: {stringCount}, expected {zeros}");

        GenericNode<int> ints = BuildGeneric(tree, v => v % 10);
        int intCount = CountItems(ints, Opaque(0));
        Check(intCount == zeros, $"generic over int: {intCount}, expected {zeros}");

        int sum = SumInt(tree);
        int empty = Nodes(tree).Count + 1;
        int weighted = Opaque(new Weighted(-4)).Sum(tree);
        Check(weighted == sum - (4 * empty), $"instance method: {weighted}");

        Summer[] summers = Opaque(new Summer[] { new PlainSummer(), new NegatingSummer() });
        Check(summers[0].Sum(tree) == sum, $"virtual method: {summers[0].Sum(tree)}, expected {sum}");
        Check(summers[1].Sum(tree) == -sum, $"override: {summers[1].Sum(tree)}, expected {-sum}");

        int offset = Opaque(3);
        int visited = 0;
        int Local(TreeNode node)
        {
            if (node == null)
            {
                return offset;
            }

            visited++;
            return Local(node.Left) + Local(node.Right) + node.Value;
        }

        int local = Local(tree);
        Check(local == sum + (3 * empty), $"local function: {local}");
        Check(visited == empty - 1, $"captured variable of the local function: {visited}");
    }

    private sealed class ManyChildren
    {
        public ManyChildren[] Children;
        public int Value;
    }

    private static ManyChildren BuildChildren(int depth, int value) =>
        new ManyChildren
        {
            Value = value,
            Children = (depth == 0)
                ? new ManyChildren[] { null }
                : new[] { BuildChildren(depth - 1, value + 1), null, BuildChildren(depth - 1, value + 2), BuildChildren(depth - 1, value + 3) }
        };

    private static int SumChildren(ManyChildren node)
    {
        if (node == null)
        {
            return 0;
        }

        int sum = node.Value;
        foreach (ManyChildren child in node.Children)
        {
            sum += SumChildren(child);
        }

        return sum;
    }

    private static int SumFirst(TreeNode node)
    {
        if (node == null)
        {
            return 1;
        }

        int left = SumFirst(node.Left);
        int right = SumSecond(node.Right);
        return (node.Value < 0) ? left + right + SumFirst(node.Right) : left + right + node.Value;
    }

    private static int SumSecond(TreeNode node)
    {
        if (node == null)
        {
            return -1;
        }

        int left = SumSecond(node.Left);
        int right = SumFirst(node.Right);
        return (node.Value > 0) ? left - right + SumSecond(node.Left) : left - right - node.Value;
    }

    private static void LoopsAndMutualRecursion(TreeNode tree)
    {
        // Each level has three times as many nodes, and each child adds 1, 2 or 3 to the value of its parent.
        int expected = 0;
        int count = 1;
        for (int depth = 0; depth <= 4; depth++)
        {
            expected += count * (2 * depth);
            count *= 3;
        }

        int fromLoop = SumChildren(BuildChildren(4, 0));
        Check(fromLoop == expected, $"recursion in a loop: {fromLoop}, expected {expected}");

        TreeNode small = BuildTree(40);
        var first = new Dictionary<TreeNode, int>();
        var second = new Dictionary<TreeNode, int>();
        List<TreeNode> nodes = Nodes(small);
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            TreeNode node = nodes[i];
            int leftFirst = (node.Left != null) ? first[node.Left] : 1;
            int leftSecond = (node.Left != null) ? second[node.Left] : -1;
            int rightFirst = (node.Right != null) ? first[node.Right] : 1;
            int rightSecond = (node.Right != null) ? second[node.Right] : -1;
            first[node] = leftFirst + rightSecond + ((node.Value < 0) ? rightFirst : node.Value);
            second[node] = leftSecond - rightFirst + ((node.Value > 0) ? leftSecond : -node.Value);
        }

        int fromMutual = SumFirst(small);
        Check(fromMutual == first[small], $"mutual recursion: {fromMutual}, expected {first[small]}");
        int fromSecond = SumSecond(small);
        Check(fromSecond == second[small], $"mutual recursion from the second: {fromSecond}, expected {second[small]}");
    }

    private static void DeepTree()
    {
        TreeNode head = null;
        for (int i = 0; i < 2000; i++)
        {
            head = new TreeNode { Value = 1, Left = head };
        }

        Check(SumInt(head) == 2000, $"deep tree: {SumInt(head)}");
    }

    // The references to the source and the copy are live across the recursive calls, which allocate and collect.
    private static TreeNode CopyTree(TreeNode node, ref int copies)
    {
        if (node == null)
        {
            return null;
        }

        var copy = new TreeNode { Value = node.Value };
        string text = node.Value.ToString();
        if (++copies % 64 == 0)
        {
            GC.Collect();
        }

        copy.Left = CopyTree(node.Left, ref copies);
        copy.Right = CopyTree(node.Right, ref copies);
        if ((copy.Value != node.Value) || (text != node.Value.ToString()))
        {
            copy.Value = int.MaxValue;
        }

        return copy;
    }

    private static void AllocatingRecursion()
    {
        int copies = 0;
        TreeNode copy = CopyTree(BuildTree(500), ref copies);
        GC.Collect();

        List<TreeNode> expected = Nodes(BuildTree(500));
        List<TreeNode> actual = Nodes(copy);
        bool same = actual.Count == expected.Count;
        for (int i = 0; same && (i < actual.Count); i++)
        {
            same = actual[i].Value == expected[i].Value;
        }

        Check(copies == 500, $"number of copied nodes: {copies}");
        Check(same, "values of the copied tree");
    }

    // Small methods with several checks, which LLVM inlines into their callers. Each failing check must throw from
    // the inlined method.
    private sealed class Store
    {
        public int[] Values;
        public bool Closed;
    }

    private static int ReadChecked(Store store, int index)
    {
        if (store == null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        if (store.Closed)
        {
            throw new InvalidOperationException();
        }

        if ((uint)index >= (uint)store.Values.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return store.Values[index];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumChecked(Store store, int start, int count)
    {
        int sum = 0;
        for (int i = start; i < start + count; i++)
        {
            sum += ReadChecked(store, i);
        }

        return sum;
    }

    private static void CheckInlinedThrow(Store store, int start, int count, Type type)
    {
        Exception caught = null;
        try
        {
            SumChecked(store, start, count);
        }
        catch (Exception e)
        {
            caught = e;
        }

        CheckTrace(caught, type, nameof(ReadChecked), 1, nameof(SumChecked));
    }

    private static void ArgumentChecks()
    {
        var store = new Store { Values = new[] { 1, 2, 3, 4 } };
        Check(SumChecked(store, 0, 4) == 10, "sum with passing checks");

        CheckInlinedThrow(null, 0, 1, typeof(ArgumentNullException));
        CheckInlinedThrow(store, 2, 3, typeof(ArgumentOutOfRangeException));
        CheckInlinedThrow(store, -1, 1, typeof(ArgumentOutOfRangeException));
        store.Closed = true;
        CheckInlinedThrow(store, 0, 1, typeof(InvalidOperationException));
    }

    private static void ExplicitTailCalls()
    {
        // The chain of right children is far too long to take stack space for each of them.
        // TODO-LLVM: 32-bit targets do not guarantee explicit tail calls, so their chain has to fit in the stack.
        int length = IntPtr.Size == 8 ? 1_000_000 : 1000;
        var leaf = new TailNode { Value = 2 };
        TailNode chain = null;
        for (int i = 0; i < length; i++)
        {
            chain = new TailNode { Value = 1, Left = (i % 1000 == 0) ? leaf : null, Right = chain };
        }

        long expected = length + (2 * (length / 1000));
        long sum = TailTrees.Sum(chain, Opaque(5L));
        Check(sum == expected + 5, $"tail calls after a test of the arguments: {sum}");

        long untilZero = TailTrees.SumUntilZero(chain, Opaque(5L));
        // The value of a node is added before both calls.
        long untilZeroExpected = (2 * length) + (2 * (2 * (length / 1000))) + 5;
        Check(untilZero == untilZeroExpected, $"tail calls after a test of a field: {untilZero}, expected {untilZeroExpected}");

        // The nodes of the chain alternate between the two methods, the first of which adds and the second of which
        // subtracts, so the chain adds nothing. All leaves hang from nodes that the second method visits.
        long even = TailTrees.SumEven(chain, Opaque(5L));
        long evenExpected = 5 - (2 * (length / 1000));
        Check(even == evenExpected, $"tail calls between two methods: {even}, expected {evenExpected}");
    }
}
