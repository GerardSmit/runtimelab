// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Code generation cases that differential fuzzing against RyuJIT (eng/pipelines/runtimelab/fuzz) found to be
// compiled wrongly with LLVM. Each case is the reduced program of one bug.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

internal static partial class Program
{
    private static readonly bool s_isWasm = OperatingSystem.IsBrowser() || OperatingSystem.IsWasi();
    private static int s_failures;

    private static int Main()
    {
        WideVectorNextToReference();
        FinallyAtEndOfLoop();
        StackObjectInStructParameter();
        StackArrayLength();
        MutualRecursionWithoutPoll();
        ForwardedArguments();
        ThrowingLeafMethods();
        EarlyExits();
        ArgumentChecks();
        ExplicitTailCalls();
        FieldAccesses();
        NullChecks();
        VectorCompares();
        VectorMethods();
        VectorShuffles();
        VectorSizes();
        PlatformPaths();
        LoadsBeforeCollection();
        UninitializedMemory();
        StackAllocations();
        LoopSpills();
        Shifts();
        PackedFields();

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

    // Hides the value of an argument from the optimizer.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T Opaque<T>(T value) => value;

    // A struct with a reference is stored field by field, so that the reference gets a write barrier. Both halves
    // of a "Vector256<T>" are one LLVM vector, which was stored once for each half: at the second half's offset,
    // the whole vector overwrote the next 16 bytes as well.
    private struct ReferenceAndVector
    {
        public object Reference;
        public Vector256<uint> Vector;
    }

    private static ReferenceAndVector s_referenceAndVector;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReferenceAndVector CreateReferenceAndVector(object reference) =>
        new ReferenceAndVector { Reference = reference, Vector = Vector256.Create(1u, 2, 3, 4, 5, 6, 7, 8) };

    private static void WideVectorNextToReference()
    {
        Vector256<uint> expected = Vector256.Create(1u, 2, 3, 4, 5, 6, 7, 8);

        s_referenceAndVector = CreateReferenceAndVector("static");
        Check(s_referenceAndVector.Vector == expected, $"static field: {s_referenceAndVector.Vector}");

        var array = new ReferenceAndVector[2];
        object sentinel = new object();
        array[1].Reference = sentinel;
        array[0] = CreateReferenceAndVector("element");
        GC.Collect();
        Check(array[0].Vector == expected, $"array element: {array[0].Vector}");
        Check(ReferenceEquals(array[0].Reference, "element"), "the reference of the stored element");
        Check(ReferenceEquals(array[1].Reference, sentinel), "the reference of the next element");
        Check(array[1].Vector == default, $"the vector of the next element: {array[1].Vector}");
    }

    // The loop polls for a GC on its back edge, which runs through the call of the finally. A poll that splits that
    // block puts the new call of the finally behind a branch from outside the try. A Checked JIT asserts on it
    // when the finally is not cloned: this one has more than the 15 statements that the JIT clones.
    private static int s_touched;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Touch(int value) => s_touched += value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Continue(int value) => value < 3;

    private static void FinallyAtEndOfLoop()
    {
        s_touched = 0;
        int i = 0;
        while (true)
        {
            try
            {
                if (!Continue(i))
                {
                    break;
                }

                Touch(i++);
            }
            finally
            {
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
                Touch(0);
            }
        }

        Check(s_touched == 3, $"sum of the touched values: {s_touched}");
    }

    // Object stack allocation gives a struct parameter that may point to a stack object a layout without GC
    // pointers. The LLVM signature of the method was built from that layout ("[8 x i8]" instead of "ptr"), while
    // callers use the signature of the call, so every later argument was read from the wrong place. The call is
    // virtual so that the method's module has no direct call that declares it first.
    private sealed class Box
    {
        public uint Value;
        public Box(uint value) => Value = value;
    }

    private struct BoxHolder
    {
        public Box Box;
        public BoxHolder(Box box) => Box = box;
    }

    private abstract class Replacer
    {
        public Box First;
        public Vector128<ushort> Result;

        public abstract Vector128<ushort> Replace(BoxHolder[] holders, BoxHolder holder, ref Box[][] boxes, ref sbyte value);
    }

    private sealed class StackReplacer : Replacer
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public override Vector128<ushort> Replace(BoxHolder[] holders, BoxHolder holder, ref Box[][] boxes, ref sbyte value)
        {
            if (First.Value == holders.Length)
            {
                s_replacedVector = Vector128.Create(-5690548393415364336L, (long)((ushort)(byte)(125 | value) * 0));
            }

            holder.Box = new Box(906029638U);
            s_replacedLength = boxes[0].Length;
            return Result;
        }
    }

    private sealed class OtherReplacer : Replacer
    {
        public override Vector128<ushort> Replace(BoxHolder[] holders, BoxHolder holder, ref Box[][] boxes, ref sbyte value) => default;
    }

    private static Vector128<long> s_replacedVector;
    private static int s_replacedLength;
    private static Box[][] s_boxes = new Box[][] { new Box[] { new Box(1), new Box(2) } };
    private static sbyte s_replacedValue = 4;
    private static Replacer[] s_replacers =
        { new OtherReplacer(), new StackReplacer { First = new Box(5), Result = Vector128.Create((ushort)7) } };

    private static void StackObjectInStructParameter()
    {
        Vector128<ushort> result =
            s_replacers[1].Replace(new BoxHolder[1], new BoxHolder(new Box(0)), ref s_boxes, ref s_replacedValue);
        Check(s_replacedLength == 2, $"length of the array behind the argument after the struct: {s_replacedLength}");
        Check(result == Vector128.Create((ushort)7), $"result: {result}");
    }

    // The JIT allocates both byte arrays on the stack, where the method itself stores their lengths. The length load
    // of the bounds check was marked as a load of immutable memory, as for an array on the GC heap, so LLVM removed
    // the store of the length and the check read what was on the stack before.
    private static int s_checksum;
    private static Vector<uint>[] s_vectors = new Vector<uint>[] { Vector128.CreateScalar(1802932878U).AsVector() };
    private static sbyte[][][][] s_jagged = new sbyte[][][][] { new sbyte[][][] { new sbyte[][] { new sbyte[] { -128 } } } };
    private static uint s_value1 = 3239805871U;
    private static uint s_value2 = 1U;
    private static bool s_replaceArray = true;
    private static sbyte s_value3 = 126;
    private static Vector128<long> s_result = Vector128.Create(9157568141577812520L, -8590881765712150914L);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Checksum<T>(T value) => s_checksum++;

    // Overwrites the stack below the caller, so that an unwritten array length reads as 0.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ClearStack()
    {
        Span<int> span = stackalloc int[512];
        span.Clear();
        return span[3];
    }

    private static void StackArrayLength()
    {
        ClearStack();
        try
        {
            CreateStackArrays(ref s_vectors[0]);
        }
        catch (IndexOutOfRangeException)
        {
            Check(false, "the length of the array was not stored");
        }
    }

    private static Vector128<long> CreateStackArrays(ref Vector<uint> vector)
    {
        if (!(s_jagged[0][0][0][0] != (ushort)0))
        {
            s_value1 = (uint)(-s_value2++);
            int[][][,] arrays = new int[][][,]
            {
                new int[][,] { new int[,] { { -2 } }, new int[,] { { 871971236 } } },
                new int[][,] { new int[,] { { 1513663116 - 1707483991 }, { 1290113970 } } }
            };
            Checksum(arrays[0][0][0, 0]);
        }

        byte[] bytes = new byte[] { 146, 1, 100 };
        if (s_replaceArray)
        {
            s_value3 = s_value3++;
            bytes = new byte[] { 0 };
            bytes[0] = 1;
            bytes[0] = bytes[0];
        }

        Checksum(vector);
        Checksum(bytes[0]);
        return s_result;
    }

    // Methods with a single call do not poll for a GC. LLVM must not turn the calls between two of them into tail
    // calls, which would make their recursion a loop without a safe point, so each call takes stack space.
    private static void MutualRecursionWithoutPoll()
    {
        const int Depth = 1000;
        byte top = 0;
        nint size = DescendFirst(Depth, ref top);
        Check(size >= Depth * 8, $"stack used by {Depth} calls: {size} bytes");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint DescendFirst(int depth, ref byte top)
    {
        if (depth == 0)
        {
            byte bottom = 0;
            return Unsafe.ByteOffset(ref bottom, ref top);
        }

        return DescendSecond(depth - 1, ref top);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint DescendSecond(int depth, ref byte top)
    {
        if (depth == 0)
        {
            byte bottom = 0;
            return Unsafe.ByteOffset(ref bottom, ref top);
        }

        return DescendFirst(depth - 1, ref top);
    }

    // Methods which only forward their arguments to a method that cannot call them back may tail call it.
    private record struct Triple(long First, long Second, long Third);

    private record struct Arguments(int Int, long Long, string Text, Triple Triple, double Double);

    private static void ForwardedArguments()
    {
        var expected = new Arguments(-1, 1L << 40, "forwarded", new Triple(2, 3, 4), 0.5);
        Arguments actual = Forward(expected.Int, expected.Long, expected.Text, expected.Triple, expected.Double);
        Check(actual == expected, $"{actual}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Arguments Forward(int number, long wide, string text, Triple triple, double real) =>
        ForwardReordered(real, triple, text, wide, number);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Arguments ForwardReordered(double real, Triple triple, string text, long wide, int number) =>
        CollectArguments(number, wide, text, triple, real);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Arguments CollectArguments(int number, long wide, string text, Triple triple, double real) =>
        new Arguments(number, wide, text, triple, real);

    // On 64-bit targets, a method whose only calls never return leaves to them with a jump and has no stack frame.
    // Its exceptions must still have it in their stack traces, and the values of its callers must survive.
    private struct ThreeLongs
    {
        public long First, Second, Third;
    }

    private sealed class Cell
    {
        public int Value;
    }

    private static void ThrowingLeafMethods()
    {
        for (int leaf = 0; leaf < 10; leaf++)
        {
            CatchFromLeaf(leaf, new object(), 100 + leaf);
        }

        int[] values = { 1, 2, 3, 4 };
        int sum = 0;
        for (int i = 0; i < 1000; i++)
        {
            sum += LeafSum(values, values.Length);
        }

        Check(sum == 10_000, $"sum of the normal path: {sum}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CatchFromLeaf(int leaf, object reference, int seed)
    {
        string text = seed.ToString();
        long wide = (long)seed << 32;
        double real = seed + 0.5;
        int[] array = { seed, seed + 1 };
        Exception caught = null;
        Type expected = null;
        string name = null;
        string message = "";

        try
        {
            switch (leaf)
            {
                case 0:
                    expected = typeof(NullReferenceException);
                    name = nameof(LeafNullReference);
                    LeafNullReference(null);
                    break;
                case 1:
                    expected = typeof(IndexOutOfRangeException);
                    name = nameof(LeafElement);
                    LeafElement(array, array.Length);
                    break;
                case 2:
                    expected = typeof(DivideByZeroException);
                    name = nameof(LeafDivide);
                    LeafDivide(seed, 0);
                    break;
                case 3:
                    expected = typeof(OverflowException);
                    name = nameof(LeafAdd);
                    LeafAdd(int.MaxValue, seed);
                    break;
                case 4:
                    expected = typeof(ArgumentOutOfRangeException);
                    name = nameof(LeafThrowHelper);
                    LeafThrowHelper(-seed);
                    break;
                case 5:
                    expected = typeof(IndexOutOfRangeException);
                    name = nameof(LeafSum);
                    LeafSum(array, array.Length + 1);
                    break;
                case 6:
                    expected = typeof(IndexOutOfRangeException);
                    name = nameof(LeafStruct);
                    LeafStruct(new long[2], 0);
                    break;
                case 7:
                    expected = typeof(ArgumentOutOfRangeException);
                    name = nameof(LeafPassesNumber);
                    message = (seed + 1).ToString();
                    LeafPassesNumber(new Cell { Value = seed });
                    break;
                case 8:
                    expected = typeof(ArgumentOutOfRangeException);
                    name = nameof(LeafPassesNumbers);
                    message = $"{seed},{wide - 1}";
                    LeafPassesNumbers(new Cell { Value = seed }, 0.5, wide);
                    break;
                default:
                    expected = typeof(IndexOutOfRangeException);
                    name = nameof(LeafManyParameters);
                    LeafManyParameters(array, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9.0, array.Length);
                    break;
            }
        }
        catch (Exception e)
        {
            caught = e;
        }

        GC.Collect();
        Check(caught?.GetType() == expected, $"exception of {name}: {caught?.GetType()}");
        Check((reference != null) && (text == seed.ToString()) && (wide == ((long)seed << 32)) &&
              (real == seed + 0.5) && (array[0] == seed) && (array[1] == seed + 1), $"values live across {name}");

        // The frames of throw helpers come before the one of the leaf method.
        string[] trace = (caught?.StackTrace ?? "").Split('\n');
        int first = Array.FindIndex(trace, line => line.Contains("at Program."));
        Check(caught?.Message.Contains(message) == true, $"number in the message of {name}: {caught?.Message}");
        if (leaf is 4 or 7 or 8)
        {
            Check((first >= 0) && trace[first].Contains(nameof(ThrowOutOfRange)), $"throw helper in the trace: {caught?.StackTrace}");
            first++;
        }

        Check((first >= 0) && (first + 1 < trace.Length) && trace[first].Contains(name) &&
              trace[first + 1].Contains(nameof(CatchFromLeaf)), $"trace of {name}: {caught?.StackTrace}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LeafNullReference(Cell cell) => cell.Value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double LeafElement(int[] array, int index) => array[index] * 0.5;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LeafDivide(int dividend, int divisor) => dividend / divisor;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LeafAdd(int left, int right) => checked(left + right);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LeafThrowHelper(int value)
    {
        if (value < 0)
        {
            ThrowOutOfRange(17);
        }

        return value;
    }

    // The numbers are not known in advance, and the jumps to the throw helpers have to pass them on.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LeafPassesNumber(Cell cell)
    {
        if (cell.Value > 0)
        {
            ThrowOutOfRange(cell.Value + 1);
        }

        return cell.Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LeafPassesNumbers(Cell cell, double real, long wide)
    {
        if ((cell.Value > 0) && (real > 0))
        {
            ThrowOutOfRange(cell.Value, wide - 1);
        }

        return wide;
    }

    [DoesNotReturn]
    private static void ThrowOutOfRange(int code) => throw new ArgumentOutOfRangeException(code.ToString());

    [DoesNotReturn]
    private static void ThrowOutOfRange(int code, long wide) => throw new ArgumentOutOfRangeException($"{code},{wide}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LeafSum(int[] array, int count)
    {
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += array[i];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ThreeLongs LeafStruct(long[] array, int index) =>
        new ThreeLongs { First = array[index], Second = array[index + 1], Third = array[index + 2] };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double LeafManyParameters(
        int[] array, int a, int b, int c, int d, int e, int f, int g, int h, int i, double j, int index) =>
        array[index] + a + b + c + d + e + f + g + h + i + j;
}
