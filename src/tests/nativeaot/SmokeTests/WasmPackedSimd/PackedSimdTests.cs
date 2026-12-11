// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Wasm;

#pragma warning disable CA1857 // Non-constant immediates are passed on purpose, to test the non-constant paths.

// Tests every PackedSimd method, for every element type it supports.
public static unsafe partial class Program
{
    private delegate Vector128<R> LoadFn<T, R>(T* address) where T : unmanaged where R : unmanaged;
    private delegate Vector128<T> LoadInsertFn<T>(T* address, Vector128<T> vector, byte index) where T : unmanaged;
    private delegate Vector128<T> LoadInsertConstFn<T>(T* address, Vector128<T> vector) where T : unmanaged;
    private delegate void StoreFn<T>(T* address, Vector128<T> source) where T : unmanaged;
    private delegate void StoreLaneFn<T>(T* address, Vector128<T> source, byte index) where T : unmanaged;
    private delegate void StoreLaneConstFn<T>(T* address, Vector128<T> source) where T : unmanaged;

    private static void TestPackedSimd()
    {
        Section("CreationAndElements");
        TestPackedSimdCreationAndElements();
        Section("Arithmetic");
        TestPackedSimdArithmetic();
        Section("Bitwise");
        TestPackedSimdBitwise();
        Section("Comparisons");
        TestPackedSimdComparisons();
        Section("FloatingPoint");
        TestPackedSimdFloatingPoint();
        Section("Conversions");
        TestPackedSimdConversions();
        Section("Memory");
        TestPackedSimdMemory();
    }

    // ------------------------------------------------------------------------------------------------------------
    // Scalar references
    // ------------------------------------------------------------------------------------------------------------

    private static int ElementBits<T>() where T : unmanaged => sizeof(T) * 8;

    private static T RAdd<T>(T x, T y) where T : INumberBase<T> => x + y;
    private static T RSub<T>(T x, T y) where T : INumberBase<T> => x - y;
    private static T RMul<T>(T x, T y) where T : INumberBase<T> => x * y;
    private static T RDiv<T>(T x, T y) where T : INumberBase<T> => x / y;
    private static T RNeg<T>(T x) where T : INumberBase<T> => -x;
    private static T RAbs<T>(T x) where T : INumberBase<T> => T.IsNegative(x) ? -x : x;
    private static T RMin<T>(T x, T y) where T : INumber<T> => T.Min(x, y);
    private static T RMax<T>(T x, T y) where T : INumber<T> => T.Max(x, y);
    private static T RPseudoMin<T>(T x, T y) where T : INumber<T> => y < x ? y : x;
    private static T RPseudoMax<T>(T x, T y) where T : INumber<T> => x < y ? y : x;
    private static T RAddSat<T>(T x, T y) where T : INumberBase<T> => T.CreateSaturating(long.CreateTruncating(x) + long.CreateTruncating(y));
    private static T RSubSat<T>(T x, T y) where T : INumberBase<T> => T.CreateSaturating(long.CreateTruncating(x) - long.CreateTruncating(y));
    private static T RAvg<T>(T x, T y) where T : INumberBase<T> => T.CreateTruncating((ulong.CreateTruncating(x) + ulong.CreateTruncating(y) + 1) >> 1);
    private static R RWideMul<T, R>(T x, T y) where T : INumberBase<T> where R : INumberBase<R> => R.CreateTruncating(Int128.CreateTruncating(x) * Int128.CreateTruncating(y));
    private static R RPairSum<T, R>(T[] a, int i) where T : INumberBase<T> where R : INumberBase<R> => R.CreateTruncating(long.CreateTruncating(a[2 * i]) + long.CreateTruncating(a[2 * i + 1]));
    private static R RSignExtend<T, R>(T x) where T : unmanaged where R : INumberBase<R> => R.CreateTruncating(SignedBits(x));
    private static R RZeroExtend<T, R>(T x) where T : unmanaged where R : INumberBase<R> => R.CreateTruncating(Bits(x));
    private static R RExtend<T, R>(T x) where T : INumberBase<T> where R : INumberBase<R> => R.CreateTruncating(x);

    private static T RShl<T>(T x, int count) where T : unmanaged => FromBits<T>(Bits(x) << (count & (ElementBits<T>() - 1)));
    private static T RSra<T>(T x, int count) where T : unmanaged => FromBits<T>((ulong)(SignedBits(x) >> (count & (ElementBits<T>() - 1))));
    private static T RSrl<T>(T x, int count) where T : unmanaged => FromBits<T>(Bits(x) >> (count & (ElementBits<T>() - 1)));

    private static T RAnd<T>(T x, T y) where T : unmanaged => FromBits<T>(Bits(x) & Bits(y));
    private static T ROr<T>(T x, T y) where T : unmanaged => FromBits<T>(Bits(x) | Bits(y));
    private static T RXor<T>(T x, T y) where T : unmanaged => FromBits<T>(Bits(x) ^ Bits(y));
    private static T RAndNot<T>(T x, T y) where T : unmanaged => FromBits<T>(Bits(x) & ~Bits(y));
    private static T RNot<T>(T x) where T : unmanaged => FromBits<T>(~Bits(x));
    private static T RSelect<T>(T x, T y, T mask) where T : unmanaged => FromBits<T>((Bits(x) & Bits(mask)) | (Bits(y) & ~Bits(mask)));

    private static bool RAnyTrue<T>(T[] a) where T : unmanaged => Array.Exists(a, x => Bits(x) != 0);
    private static bool RAllTrue<T>(T[] a) where T : unmanaged => Array.TrueForAll(a, x => Bits(x) != 0);
    private static int RBitmask<T>(T[] a) where T : unmanaged
    {
        int result = 0;
        for (int i = 0; i < a.Length; i++)
        {
            result |= (SignedBits(a[i]) < 0 ? 1 : 0) << i;
        }
        return result;
    }

    private static int RSatInt32(double x) => double.IsNaN(x) ? 0 : x >= 2147483648.0 ? int.MaxValue : x <= -2147483649.0 ? int.MinValue : (int)Math.Truncate(x);
    private static uint RSatUInt32(double x) => double.IsNaN(x) ? 0 : x >= 4294967296.0 ? uint.MaxValue : x <= -1.0 ? 0 : (uint)Math.Truncate(x);

    private static short RQ15(short x, short y) => short.CreateSaturating((x * y + 0x4000) >> 15);

    // ------------------------------------------------------------------------------------------------------------
    // Creation and element access
    // ------------------------------------------------------------------------------------------------------------

    private static void TestSplat<T>(Func<T, Vector128<T>> body, Func<T, Vector128<T>> inline) where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        foreach (T x in Pool<T>())
        {
            CheckVector("Splat", body(x), i => x, x.ToString());
            CheckVector("Splat", inline(x), i => x, x.ToString());
        }
    }

    private static void TestExtractScalar<T, R>(Func<Vector128<T>, byte, R> body, Func<Vector128<T>, R> first, Func<Vector128<T>, R> last,
                                                Func<T, R> widen)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged
    {
        string name = $"ExtractScalar<{typeof(T).Name}>";
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            Vector128<T> vector = ToVector(a);
            for (int i = 0; i < a.Length; i++)
            {
                CheckScalar(name, body(vector, (byte)i), widen(a[i]), Format(a) + ", " + i);
            }
            CheckScalar(name, first(vector), widen(a[0]), Format(a) + ", first");
            CheckScalar(name, last(vector), widen(a[a.Length - 1]), Format(a) + ", last");
        }

        // An out of range index throws.
        bool threw = false;
        try
        {
            body(default, (byte)Vector128<T>.Count);
        }
        catch (ArgumentOutOfRangeException)
        {
            threw = true;
        }
        Check(name + " out of range", threw);
    }

    private static void TestReplaceScalar<T, S, R>(Func<Vector128<T>, byte, S, Vector128<R>> body, Func<Vector128<T>, S, Vector128<R>> first,
                                                   Func<Vector128<T>, S, Vector128<R>> last, Func<T, S> widen)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged
    {
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            T b = Inputs<T>(seed + 1)[0];
            Vector128<T> vector = ToVector(a);
            string inputs = Format(a) + ", " + b;
            for (int index = 0; index < a.Length; index++)
            {
                CheckVector("ReplaceScalar", body(vector, (byte)index, widen(b)).As<R, T>(), i => i == index ? b : a[i], inputs + ", " + index);
            }
            CheckVector("ReplaceScalar", first(vector, widen(b)).As<R, T>(), i => i == 0 ? b : a[i], inputs + ", first");
            CheckVector("ReplaceScalar", last(vector, widen(b)).As<R, T>(), i => i == a.Length - 1 ? b : a[i], inputs + ", last");
        }
    }

    private static void TestSwizzle<T>(Func<Vector128<T>, Vector128<T>, Vector128<T>> body, Func<Vector128<T>, Vector128<T>, Vector128<T>> inline,
                                       Func<Vector128<T>, Vector128<T>> constant, byte[] constantIndices)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            T[] indices = new T[16];
            for (int i = 0; i < indices.Length; i++)
            {
                // Mostly in range, sometimes out of range (including "negative" indices).
                indices[i] = T.CreateTruncating(seed < 4 ? (i * 7 + seed) % 16 : (i * 29 + seed * 13) % 40 - 8);
            }
            string inputs = Format(a) + ", " + Format(indices);
            Func<int, T> expected = i => Bits(indices[i]) < 16 ? a[Bits(indices[i])] : default;
            CheckVector("Swizzle", body(ToVector(a), ToVector(indices)), expected, inputs);
            CheckVector("Swizzle", inline(ToVector(a), ToVector(indices)), expected, inputs);
            CheckVector("Swizzle(constant)", constant(ToVector(a)), i => constantIndices[i] < 16 ? a[constantIndices[i]] : default, Format(a));
        }
    }

    private static void TestPackedSimdCreationAndElements()
    {
        TestSplat<sbyte>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<byte>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<short>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<ushort>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<int>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<uint>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<long>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<ulong>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<float>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<double>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<nint>(PackedSimd.Splat, x => PackedSimd.Splat(x));
        TestSplat<nuint>(PackedSimd.Splat, x => PackedSimd.Splat(x));

        TestExtractScalar<sbyte, int>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 15), x => x);
        TestExtractScalar<byte, uint>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 15), x => x);
        TestExtractScalar<short, int>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 7), x => x);
        TestExtractScalar<ushort, uint>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 7), x => x);
        TestExtractScalar<int, int>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 3), x => x);
        TestExtractScalar<uint, uint>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 3), x => x);
        TestExtractScalar<long, long>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 1), x => x);
        TestExtractScalar<ulong, ulong>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 1), x => x);
        TestExtractScalar<float, float>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 3), x => x);
        TestExtractScalar<double, double>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 1), x => x);
        TestExtractScalar<nint, nint>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 3), x => x);
        TestExtractScalar<nuint, nuint>(PackedSimd.ExtractScalar, v => PackedSimd.ExtractScalar(v, 0), v => PackedSimd.ExtractScalar(v, 3), x => x);

        TestReplaceScalar<sbyte, int, sbyte>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 15, x), x => x);
        TestReplaceScalar<byte, uint, byte>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 15, x), x => x);
        TestReplaceScalar<short, int, short>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 7, x), x => x);
        TestReplaceScalar<ushort, uint, ushort>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 7, x), x => x);
        TestReplaceScalar<int, int, int>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 3, x), x => x);
        TestReplaceScalar<uint, uint, int>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 3, x), x => x);
        TestReplaceScalar<long, long, long>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 1, x), x => x);
        TestReplaceScalar<ulong, ulong, ulong>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 1, x), x => x);
        TestReplaceScalar<float, float, float>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 3, x), x => x);
        TestReplaceScalar<double, double, double>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 1, x), x => x);
        TestReplaceScalar<nint, nint, nint>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 3, x), x => x);
        TestReplaceScalar<nuint, nuint, nuint>(PackedSimd.ReplaceScalar, (v, x) => PackedSimd.ReplaceScalar(v, 0, x), (v, x) => PackedSimd.ReplaceScalar(v, 3, x), x => x);

        byte[] constantIndices = [15, 0, 14, 1, 16, 2, 255, 3, 8, 8, 8, 8, 31, 5, 6, 7];
        TestSwizzle<sbyte>(PackedSimd.Swizzle, (v, i) => PackedSimd.Swizzle(v, i),
                           v => PackedSimd.Swizzle(v, Vector128.Create(15, 0, 14, 1, 16, 2, -1, 3, 8, 8, 8, 8, 31, 5, 6, 7)), constantIndices);
        TestSwizzle<byte>(PackedSimd.Swizzle, (v, i) => PackedSimd.Swizzle(v, i),
                          v => PackedSimd.Swizzle(v, Vector128.Create((byte)15, 0, 14, 1, 16, 2, 255, 3, 8, 8, 8, 8, 31, 5, 6, 7)), constantIndices);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Arithmetic
    // ------------------------------------------------------------------------------------------------------------

    private static void TestPackedSimdArithmetic()
    {
        Binary<sbyte>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<byte>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<short>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<ushort>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<int>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<uint>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<long>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<ulong>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<float>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<double>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<nint>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);
        Binary<nuint>("Add", PackedSimd.Add, (a, b) => PackedSimd.Add(a, b), RAdd);

        Binary<sbyte>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<byte>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<short>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<ushort>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<int>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<uint>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<long>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<ulong>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<float>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<double>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<nint>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);
        Binary<nuint>("Subtract", PackedSimd.Subtract, (a, b) => PackedSimd.Subtract(a, b), RSub);

        Binary<short>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);
        Binary<ushort>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);
        Binary<int>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);
        Binary<uint>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);
        Binary<long>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);
        Binary<ulong>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);
        Binary<float>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);
        Binary<double>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);
        Binary<nint>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);
        Binary<nuint>("Multiply", PackedSimd.Multiply, (a, b) => PackedSimd.Multiply(a, b), RMul);

        Binary<float>("Divide", PackedSimd.Divide, (a, b) => PackedSimd.Divide(a, b), RDiv);
        Binary<double>("Divide", PackedSimd.Divide, (a, b) => PackedSimd.Divide(a, b), RDiv);

        Binary<short, int>("Dot", PackedSimd.Dot, (a, b) => PackedSimd.Dot(a, b),
                           (a, b, i) => (int)((long)a[2 * i] * b[2 * i] + (long)a[2 * i + 1] * b[2 * i + 1]));

        Unary<sbyte>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<byte>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<short>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<ushort>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<int>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<uint>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<long>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<ulong>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<float>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<double>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<nint>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);
        Unary<nuint>("Negate", PackedSimd.Negate, a => PackedSimd.Negate(a), RNeg);

        Unary<sbyte>("Abs", PackedSimd.Abs, a => PackedSimd.Abs(a), RAbs);
        Unary<short>("Abs", PackedSimd.Abs, a => PackedSimd.Abs(a), RAbs);
        Unary<int>("Abs", PackedSimd.Abs, a => PackedSimd.Abs(a), RAbs);
        Unary<long>("Abs", PackedSimd.Abs, a => PackedSimd.Abs(a), RAbs);
        Unary<float>("Abs", PackedSimd.Abs, a => PackedSimd.Abs(a), RAbs);
        Unary<double>("Abs", PackedSimd.Abs, a => PackedSimd.Abs(a), RAbs);
        Unary<nint>("Abs", PackedSimd.Abs, a => PackedSimd.Abs(a), RAbs);

        Binary<sbyte>("Min", PackedSimd.Min, (a, b) => PackedSimd.Min(a, b), RMin);
        Binary<byte>("Min", PackedSimd.Min, (a, b) => PackedSimd.Min(a, b), RMin);
        Binary<short>("Min", PackedSimd.Min, (a, b) => PackedSimd.Min(a, b), RMin);
        Binary<ushort>("Min", PackedSimd.Min, (a, b) => PackedSimd.Min(a, b), RMin);
        Binary<int>("Min", PackedSimd.Min, (a, b) => PackedSimd.Min(a, b), RMin);
        Binary<uint>("Min", PackedSimd.Min, (a, b) => PackedSimd.Min(a, b), RMin);
        Binary<float>("Min", PackedSimd.Min, (a, b) => PackedSimd.Min(a, b), RMin);
        Binary<double>("Min", PackedSimd.Min, (a, b) => PackedSimd.Min(a, b), RMin);

        Binary<sbyte>("Max", PackedSimd.Max, (a, b) => PackedSimd.Max(a, b), RMax);
        Binary<byte>("Max", PackedSimd.Max, (a, b) => PackedSimd.Max(a, b), RMax);
        Binary<short>("Max", PackedSimd.Max, (a, b) => PackedSimd.Max(a, b), RMax);
        Binary<ushort>("Max", PackedSimd.Max, (a, b) => PackedSimd.Max(a, b), RMax);
        Binary<int>("Max", PackedSimd.Max, (a, b) => PackedSimd.Max(a, b), RMax);
        Binary<uint>("Max", PackedSimd.Max, (a, b) => PackedSimd.Max(a, b), RMax);
        Binary<float>("Max", PackedSimd.Max, (a, b) => PackedSimd.Max(a, b), RMax);
        Binary<double>("Max", PackedSimd.Max, (a, b) => PackedSimd.Max(a, b), RMax);

        Binary<float>("PseudoMin", PackedSimd.PseudoMin, (a, b) => PackedSimd.PseudoMin(a, b), RPseudoMin);
        Binary<double>("PseudoMin", PackedSimd.PseudoMin, (a, b) => PackedSimd.PseudoMin(a, b), RPseudoMin);
        Binary<float>("PseudoMax", PackedSimd.PseudoMax, (a, b) => PackedSimd.PseudoMax(a, b), RPseudoMax);
        Binary<double>("PseudoMax", PackedSimd.PseudoMax, (a, b) => PackedSimd.PseudoMax(a, b), RPseudoMax);

        Binary<sbyte>("AddSaturate", PackedSimd.AddSaturate, (a, b) => PackedSimd.AddSaturate(a, b), RAddSat);
        Binary<byte>("AddSaturate", PackedSimd.AddSaturate, (a, b) => PackedSimd.AddSaturate(a, b), RAddSat);
        Binary<short>("AddSaturate", PackedSimd.AddSaturate, (a, b) => PackedSimd.AddSaturate(a, b), RAddSat);
        Binary<ushort>("AddSaturate", PackedSimd.AddSaturate, (a, b) => PackedSimd.AddSaturate(a, b), RAddSat);

        Binary<sbyte>("SubtractSaturate", PackedSimd.SubtractSaturate, (a, b) => PackedSimd.SubtractSaturate(a, b), RSubSat);
        Binary<byte>("SubtractSaturate", PackedSimd.SubtractSaturate, (a, b) => PackedSimd.SubtractSaturate(a, b), RSubSat);
        Binary<short>("SubtractSaturate", PackedSimd.SubtractSaturate, (a, b) => PackedSimd.SubtractSaturate(a, b), RSubSat);
        Binary<ushort>("SubtractSaturate", PackedSimd.SubtractSaturate, (a, b) => PackedSimd.SubtractSaturate(a, b), RSubSat);

        Binary<short>("MultiplyRoundedSaturateQ15", PackedSimd.MultiplyRoundedSaturateQ15, (a, b) => PackedSimd.MultiplyRoundedSaturateQ15(a, b), RQ15);

        Binary<byte>("AverageRounded", PackedSimd.AverageRounded, (a, b) => PackedSimd.AverageRounded(a, b), RAvg);
        Binary<ushort>("AverageRounded", PackedSimd.AverageRounded, (a, b) => PackedSimd.AverageRounded(a, b), RAvg);

        Binary<sbyte, short>("MultiplyWideningLower", PackedSimd.MultiplyWideningLower, (a, b) => PackedSimd.MultiplyWideningLower(a, b), (a, b, i) => RWideMul<sbyte, short>(a[i], b[i]));
        Binary<byte, ushort>("MultiplyWideningLower", PackedSimd.MultiplyWideningLower, (a, b) => PackedSimd.MultiplyWideningLower(a, b), (a, b, i) => RWideMul<byte, ushort>(a[i], b[i]));
        Binary<short, int>("MultiplyWideningLower", PackedSimd.MultiplyWideningLower, (a, b) => PackedSimd.MultiplyWideningLower(a, b), (a, b, i) => RWideMul<short, int>(a[i], b[i]));
        Binary<ushort, uint>("MultiplyWideningLower", PackedSimd.MultiplyWideningLower, (a, b) => PackedSimd.MultiplyWideningLower(a, b), (a, b, i) => RWideMul<ushort, uint>(a[i], b[i]));
        Binary<int, long>("MultiplyWideningLower", PackedSimd.MultiplyWideningLower, (a, b) => PackedSimd.MultiplyWideningLower(a, b), (a, b, i) => RWideMul<int, long>(a[i], b[i]));
        Binary<uint, ulong>("MultiplyWideningLower", PackedSimd.MultiplyWideningLower, (a, b) => PackedSimd.MultiplyWideningLower(a, b), (a, b, i) => RWideMul<uint, ulong>(a[i], b[i]));

        Binary<sbyte, short>("MultiplyWideningUpper", PackedSimd.MultiplyWideningUpper, (a, b) => PackedSimd.MultiplyWideningUpper(a, b), (a, b, i) => RWideMul<sbyte, short>(a[i + 8], b[i + 8]));
        Binary<byte, ushort>("MultiplyWideningUpper", PackedSimd.MultiplyWideningUpper, (a, b) => PackedSimd.MultiplyWideningUpper(a, b), (a, b, i) => RWideMul<byte, ushort>(a[i + 8], b[i + 8]));
        Binary<short, int>("MultiplyWideningUpper", PackedSimd.MultiplyWideningUpper, (a, b) => PackedSimd.MultiplyWideningUpper(a, b), (a, b, i) => RWideMul<short, int>(a[i + 4], b[i + 4]));
        Binary<ushort, uint>("MultiplyWideningUpper", PackedSimd.MultiplyWideningUpper, (a, b) => PackedSimd.MultiplyWideningUpper(a, b), (a, b, i) => RWideMul<ushort, uint>(a[i + 4], b[i + 4]));
        Binary<int, long>("MultiplyWideningUpper", PackedSimd.MultiplyWideningUpper, (a, b) => PackedSimd.MultiplyWideningUpper(a, b), (a, b, i) => RWideMul<int, long>(a[i + 2], b[i + 2]));
        Binary<uint, ulong>("MultiplyWideningUpper", PackedSimd.MultiplyWideningUpper, (a, b) => PackedSimd.MultiplyWideningUpper(a, b), (a, b, i) => RWideMul<uint, ulong>(a[i + 2], b[i + 2]));

        Unary<sbyte, short>("AddPairwiseWidening", PackedSimd.AddPairwiseWidening, a => PackedSimd.AddPairwiseWidening(a), RPairSum<sbyte, short>);
        Unary<byte, ushort>("AddPairwiseWidening", PackedSimd.AddPairwiseWidening, a => PackedSimd.AddPairwiseWidening(a), RPairSum<byte, ushort>);
        Unary<short, int>("AddPairwiseWidening", PackedSimd.AddPairwiseWidening, a => PackedSimd.AddPairwiseWidening(a), RPairSum<short, int>);
        Unary<ushort, uint>("AddPairwiseWidening", PackedSimd.AddPairwiseWidening, a => PackedSimd.AddPairwiseWidening(a), RPairSum<ushort, uint>);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Bitwise operations and shifts
    // ------------------------------------------------------------------------------------------------------------

    private static void TestPackedSimdBitwise()
    {
        Shift<sbyte>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);
        Shift<byte>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);
        Shift<short>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);
        Shift<ushort>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);
        Shift<int>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);
        Shift<uint>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);
        Shift<long>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);
        Shift<ulong>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);
        Shift<nint>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);
        Shift<nuint>("ShiftLeft", PackedSimd.ShiftLeft, (a, c) => PackedSimd.ShiftLeft(a, c), RShl);

        Shift<sbyte>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);
        Shift<byte>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);
        Shift<short>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);
        Shift<ushort>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);
        Shift<int>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);
        Shift<uint>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);
        Shift<long>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);
        Shift<ulong>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);
        Shift<nint>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);
        Shift<nuint>("ShiftRightArithmetic", PackedSimd.ShiftRightArithmetic, (a, c) => PackedSimd.ShiftRightArithmetic(a, c), RSra);

        Shift<sbyte>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);
        Shift<byte>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);
        Shift<short>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);
        Shift<ushort>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);
        Shift<int>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);
        Shift<uint>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);
        Shift<long>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);
        Shift<ulong>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);
        Shift<nint>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);
        Shift<nuint>("ShiftRightLogical", PackedSimd.ShiftRightLogical, (a, c) => PackedSimd.ShiftRightLogical(a, c), RSrl);

        // Constant shift counts.
        Unary<int>("ShiftLeft(5)", a => PackedSimd.ShiftLeft(a, 5), a => PackedSimd.ShiftLeft(a, 37), x => RShl(x, 5));
        Unary<sbyte>("ShiftRightArithmetic(3)", a => PackedSimd.ShiftRightArithmetic(a, 3), a => PackedSimd.ShiftRightArithmetic(a, 11), x => RSra(x, 3));
        Unary<ulong>("ShiftRightLogical(60)", a => PackedSimd.ShiftRightLogical(a, 60), a => PackedSimd.ShiftRightLogical(a, 124), x => RSrl(x, 60));

        Binary<sbyte>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<byte>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<short>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<ushort>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<int>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<uint>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<long>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<ulong>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<float>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<double>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<nint>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);
        Binary<nuint>("And", PackedSimd.And, (a, b) => PackedSimd.And(a, b), RAnd);

        Binary<sbyte>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<byte>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<short>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<ushort>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<int>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<uint>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<long>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<ulong>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<float>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<double>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<nint>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);
        Binary<nuint>("Or", PackedSimd.Or, (a, b) => PackedSimd.Or(a, b), ROr);

        Binary<sbyte>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<byte>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<short>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<ushort>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<int>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<uint>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<long>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<ulong>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<float>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<double>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<nint>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);
        Binary<nuint>("Xor", PackedSimd.Xor, (a, b) => PackedSimd.Xor(a, b), RXor);

        Binary<sbyte>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<byte>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<short>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<ushort>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<int>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<uint>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<long>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<ulong>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<float>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<double>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<nint>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);
        Binary<nuint>("AndNot", PackedSimd.AndNot, (a, b) => PackedSimd.AndNot(a, b), RAndNot);

        Unary<sbyte>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<byte>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<short>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<ushort>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<int>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<uint>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<long>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<ulong>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<float>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<double>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<nint>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);
        Unary<nuint>("Not", PackedSimd.Not, a => PackedSimd.Not(a), RNot);

        Ternary<sbyte>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<byte>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<short>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<ushort>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<int>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<uint>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<long>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<ulong>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<float>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<double>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<nint>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);
        Ternary<nuint>("BitwiseSelect", PackedSimd.BitwiseSelect, (a, b, c) => PackedSimd.BitwiseSelect(a, b, c), RSelect);

        Unary<byte>("PopCount", PackedSimd.PopCount, a => PackedSimd.PopCount(a), x => (byte)BitOperations.PopCount(x));
    }

    // ------------------------------------------------------------------------------------------------------------
    // Comparisons and lane tests
    // ------------------------------------------------------------------------------------------------------------

    private static void Compare<T>(string name, Func<Vector128<T>, Vector128<T>, Vector128<T>> body,
                                   Func<Vector128<T>, Vector128<T>, Vector128<T>> inline, Func<T, T, bool> predicate)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        Binary<T>(name, body, inline, (x, y) => Mask<T>(predicate(x, y)));
        // Also compare elements with themselves.
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            CheckVector(name, inline(ToVector(a), ToVector(a)), i => Mask<T>(predicate(a[i], a[i])), Format(a));
        }
    }

    private static bool REq<T>(T x, T y) where T : INumber<T> => x == y;
    private static bool RNe<T>(T x, T y) where T : INumber<T> => x != y;
    private static bool RLt<T>(T x, T y) where T : INumber<T> => x < y;
    private static bool RLe<T>(T x, T y) where T : INumber<T> => x <= y;
    private static bool RGt<T>(T x, T y) where T : INumber<T> => x > y;
    private static bool RGe<T>(T x, T y) where T : INumber<T> => x >= y;

    private static void TestPackedSimdComparisons()
    {
        Compare<sbyte>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<byte>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<short>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<ushort>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<int>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<uint>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<long>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<ulong>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<float>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<double>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<nint>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);
        Compare<nuint>("CompareEqual", PackedSimd.CompareEqual, (a, b) => PackedSimd.CompareEqual(a, b), REq);

        Compare<sbyte>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<byte>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<short>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<ushort>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<int>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<uint>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<long>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<ulong>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<float>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<double>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<nint>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);
        Compare<nuint>("CompareNotEqual", PackedSimd.CompareNotEqual, (a, b) => PackedSimd.CompareNotEqual(a, b), RNe);

        Compare<sbyte>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<byte>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<short>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<ushort>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<int>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<uint>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<long>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<ulong>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<float>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<double>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<nint>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);
        Compare<nuint>("CompareLessThan", PackedSimd.CompareLessThan, (a, b) => PackedSimd.CompareLessThan(a, b), RLt);

        Compare<sbyte>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<byte>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<short>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<ushort>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<int>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<uint>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<long>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<ulong>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<float>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<double>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<nint>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);
        Compare<nuint>("CompareLessThanOrEqual", PackedSimd.CompareLessThanOrEqual, (a, b) => PackedSimd.CompareLessThanOrEqual(a, b), RLe);

        Compare<sbyte>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<byte>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<short>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<ushort>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<int>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<uint>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<long>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<ulong>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<float>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<double>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<nint>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);
        Compare<nuint>("CompareGreaterThan", PackedSimd.CompareGreaterThan, (a, b) => PackedSimd.CompareGreaterThan(a, b), RGt);

        Compare<sbyte>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<byte>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<short>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<ushort>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<int>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<uint>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<long>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<ulong>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<float>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<double>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<nint>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);
        Compare<nuint>("CompareGreaterThanOrEqual", PackedSimd.CompareGreaterThanOrEqual, (a, b) => PackedSimd.CompareGreaterThanOrEqual(a, b), RGe);

        Reduce<sbyte, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<byte, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<short, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<ushort, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<int, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<uint, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<long, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<ulong, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<float, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<double, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<nint, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);
        Reduce<nuint, bool>("AnyTrue", PackedSimd.AnyTrue, a => PackedSimd.AnyTrue(a), RAnyTrue);

        Reduce<sbyte, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);
        Reduce<byte, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);
        Reduce<short, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);
        Reduce<ushort, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);
        Reduce<int, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);
        Reduce<uint, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);
        Reduce<long, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);
        Reduce<ulong, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);
        Reduce<nint, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);
        Reduce<nuint, bool>("AllTrue", PackedSimd.AllTrue, a => PackedSimd.AllTrue(a), RAllTrue);

        Reduce<sbyte, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
        Reduce<byte, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
        Reduce<short, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
        Reduce<ushort, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
        Reduce<int, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
        Reduce<uint, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
        Reduce<long, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
        Reduce<ulong, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
        Reduce<nint, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
        Reduce<nuint, int>("Bitmask", PackedSimd.Bitmask, a => PackedSimd.Bitmask(a), RBitmask);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Floating point
    // ------------------------------------------------------------------------------------------------------------

    private static void TestPackedSimdFloatingPoint()
    {
        Unary<float>("Sqrt", PackedSimd.Sqrt, a => PackedSimd.Sqrt(a), MathF.Sqrt);
        Unary<double>("Sqrt", PackedSimd.Sqrt, a => PackedSimd.Sqrt(a), Math.Sqrt);
        Unary<float>("Ceiling", PackedSimd.Ceiling, a => PackedSimd.Ceiling(a), MathF.Ceiling);
        Unary<double>("Ceiling", PackedSimd.Ceiling, a => PackedSimd.Ceiling(a), Math.Ceiling);
        Unary<float>("Floor", PackedSimd.Floor, a => PackedSimd.Floor(a), MathF.Floor);
        Unary<double>("Floor", PackedSimd.Floor, a => PackedSimd.Floor(a), Math.Floor);
        Unary<float>("Truncate", PackedSimd.Truncate, a => PackedSimd.Truncate(a), MathF.Truncate);
        Unary<double>("Truncate", PackedSimd.Truncate, a => PackedSimd.Truncate(a), Math.Truncate);
        Unary<float>("RoundToNearest", PackedSimd.RoundToNearest, a => PackedSimd.RoundToNearest(a), MathF.Round);
        Unary<double>("RoundToNearest", PackedSimd.RoundToNearest, a => PackedSimd.RoundToNearest(a), Math.Round);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Conversions, widening and narrowing
    // ------------------------------------------------------------------------------------------------------------

    private static void TestPackedSimdConversions()
    {
        Unary<int, float>("ConvertToSingle", PackedSimd.ConvertToSingle, a => PackedSimd.ConvertToSingle(a), (a, i) => a[i]);
        Unary<uint, float>("ConvertToSingle", PackedSimd.ConvertToSingle, a => PackedSimd.ConvertToSingle(a), (a, i) => a[i]);
        Unary<double, float>("ConvertToSingle", PackedSimd.ConvertToSingle, a => PackedSimd.ConvertToSingle(a), (a, i) => i < 2 ? (float)a[i] : 0f);

        Unary<int, double>("ConvertToDoubleLower", PackedSimd.ConvertToDoubleLower, a => PackedSimd.ConvertToDoubleLower(a), (a, i) => a[i]);
        Unary<uint, double>("ConvertToDoubleLower", PackedSimd.ConvertToDoubleLower, a => PackedSimd.ConvertToDoubleLower(a), (a, i) => a[i]);
        Unary<float, double>("ConvertToDoubleLower", PackedSimd.ConvertToDoubleLower, a => PackedSimd.ConvertToDoubleLower(a), (a, i) => a[i]);

        Unary<float, int>("ConvertToInt32Saturate", PackedSimd.ConvertToInt32Saturate, a => PackedSimd.ConvertToInt32Saturate(a), (a, i) => RSatInt32(a[i]));
        Unary<double, int>("ConvertToInt32Saturate", PackedSimd.ConvertToInt32Saturate, a => PackedSimd.ConvertToInt32Saturate(a), (a, i) => i < 2 ? RSatInt32(a[i]) : 0);
        Unary<float, uint>("ConvertToUInt32Saturate", PackedSimd.ConvertToUInt32Saturate, a => PackedSimd.ConvertToUInt32Saturate(a), (a, i) => RSatUInt32(a[i]));
        Unary<double, uint>("ConvertToUInt32Saturate", PackedSimd.ConvertToUInt32Saturate, a => PackedSimd.ConvertToUInt32Saturate(a), (a, i) => i < 2 ? RSatUInt32(a[i]) : 0u);

        Binary<short, sbyte>("ConvertNarrowingSaturateSigned", PackedSimd.ConvertNarrowingSaturateSigned, (a, b) => PackedSimd.ConvertNarrowingSaturateSigned(a, b),
                             (a, b, i) => sbyte.CreateSaturating(i < 8 ? a[i] : b[i - 8]));
        Binary<int, short>("ConvertNarrowingSaturateSigned", PackedSimd.ConvertNarrowingSaturateSigned, (a, b) => PackedSimd.ConvertNarrowingSaturateSigned(a, b),
                           (a, b, i) => short.CreateSaturating(i < 4 ? a[i] : b[i - 4]));
        Binary<short, byte>("ConvertNarrowingSaturateUnsigned", PackedSimd.ConvertNarrowingSaturateUnsigned, (a, b) => PackedSimd.ConvertNarrowingSaturateUnsigned(a, b),
                            (a, b, i) => byte.CreateSaturating(i < 8 ? a[i] : b[i - 8]));
        Binary<int, ushort>("ConvertNarrowingSaturateUnsigned", PackedSimd.ConvertNarrowingSaturateUnsigned, (a, b) => PackedSimd.ConvertNarrowingSaturateUnsigned(a, b),
                            (a, b, i) => ushort.CreateSaturating(i < 4 ? a[i] : b[i - 4]));

        // Sign and zero extension, regardless of the signedness of the elements.
        Unary<sbyte, short>("SignExtendWideningLower", PackedSimd.SignExtendWideningLower, a => PackedSimd.SignExtendWideningLower(a), (a, i) => RSignExtend<sbyte, short>(a[i]));
        Unary<byte, ushort>("SignExtendWideningLower", PackedSimd.SignExtendWideningLower, a => PackedSimd.SignExtendWideningLower(a), (a, i) => RSignExtend<byte, ushort>(a[i]));
        Unary<short, int>("SignExtendWideningLower", PackedSimd.SignExtendWideningLower, a => PackedSimd.SignExtendWideningLower(a), (a, i) => RSignExtend<short, int>(a[i]));
        Unary<ushort, uint>("SignExtendWideningLower", PackedSimd.SignExtendWideningLower, a => PackedSimd.SignExtendWideningLower(a), (a, i) => RSignExtend<ushort, uint>(a[i]));
        Unary<int, long>("SignExtendWideningLower", PackedSimd.SignExtendWideningLower, a => PackedSimd.SignExtendWideningLower(a), (a, i) => RSignExtend<int, long>(a[i]));
        Unary<uint, ulong>("SignExtendWideningLower", PackedSimd.SignExtendWideningLower, a => PackedSimd.SignExtendWideningLower(a), (a, i) => RSignExtend<uint, ulong>(a[i]));

        Unary<sbyte, short>("SignExtendWideningUpper", PackedSimd.SignExtendWideningUpper, a => PackedSimd.SignExtendWideningUpper(a), (a, i) => RSignExtend<sbyte, short>(a[i + 8]));
        Unary<byte, ushort>("SignExtendWideningUpper", PackedSimd.SignExtendWideningUpper, a => PackedSimd.SignExtendWideningUpper(a), (a, i) => RSignExtend<byte, ushort>(a[i + 8]));
        Unary<short, int>("SignExtendWideningUpper", PackedSimd.SignExtendWideningUpper, a => PackedSimd.SignExtendWideningUpper(a), (a, i) => RSignExtend<short, int>(a[i + 4]));
        Unary<ushort, uint>("SignExtendWideningUpper", PackedSimd.SignExtendWideningUpper, a => PackedSimd.SignExtendWideningUpper(a), (a, i) => RSignExtend<ushort, uint>(a[i + 4]));
        Unary<int, long>("SignExtendWideningUpper", PackedSimd.SignExtendWideningUpper, a => PackedSimd.SignExtendWideningUpper(a), (a, i) => RSignExtend<int, long>(a[i + 2]));
        Unary<uint, ulong>("SignExtendWideningUpper", PackedSimd.SignExtendWideningUpper, a => PackedSimd.SignExtendWideningUpper(a), (a, i) => RSignExtend<uint, ulong>(a[i + 2]));

        Unary<sbyte, short>("ZeroExtendWideningLower", PackedSimd.ZeroExtendWideningLower, a => PackedSimd.ZeroExtendWideningLower(a), (a, i) => RZeroExtend<sbyte, short>(a[i]));
        Unary<byte, ushort>("ZeroExtendWideningLower", PackedSimd.ZeroExtendWideningLower, a => PackedSimd.ZeroExtendWideningLower(a), (a, i) => RZeroExtend<byte, ushort>(a[i]));
        Unary<short, int>("ZeroExtendWideningLower", PackedSimd.ZeroExtendWideningLower, a => PackedSimd.ZeroExtendWideningLower(a), (a, i) => RZeroExtend<short, int>(a[i]));
        Unary<ushort, uint>("ZeroExtendWideningLower", PackedSimd.ZeroExtendWideningLower, a => PackedSimd.ZeroExtendWideningLower(a), (a, i) => RZeroExtend<ushort, uint>(a[i]));
        Unary<int, long>("ZeroExtendWideningLower", PackedSimd.ZeroExtendWideningLower, a => PackedSimd.ZeroExtendWideningLower(a), (a, i) => RZeroExtend<int, long>(a[i]));
        Unary<uint, ulong>("ZeroExtendWideningLower", PackedSimd.ZeroExtendWideningLower, a => PackedSimd.ZeroExtendWideningLower(a), (a, i) => RZeroExtend<uint, ulong>(a[i]));

        Unary<sbyte, short>("ZeroExtendWideningUpper", PackedSimd.ZeroExtendWideningUpper, a => PackedSimd.ZeroExtendWideningUpper(a), (a, i) => RZeroExtend<sbyte, short>(a[i + 8]));
        Unary<byte, ushort>("ZeroExtendWideningUpper", PackedSimd.ZeroExtendWideningUpper, a => PackedSimd.ZeroExtendWideningUpper(a), (a, i) => RZeroExtend<byte, ushort>(a[i + 8]));
        Unary<short, int>("ZeroExtendWideningUpper", PackedSimd.ZeroExtendWideningUpper, a => PackedSimd.ZeroExtendWideningUpper(a), (a, i) => RZeroExtend<short, int>(a[i + 4]));
        Unary<ushort, uint>("ZeroExtendWideningUpper", PackedSimd.ZeroExtendWideningUpper, a => PackedSimd.ZeroExtendWideningUpper(a), (a, i) => RZeroExtend<ushort, uint>(a[i + 4]));
        Unary<int, long>("ZeroExtendWideningUpper", PackedSimd.ZeroExtendWideningUpper, a => PackedSimd.ZeroExtendWideningUpper(a), (a, i) => RZeroExtend<int, long>(a[i + 2]));
        Unary<uint, ulong>("ZeroExtendWideningUpper", PackedSimd.ZeroExtendWideningUpper, a => PackedSimd.ZeroExtendWideningUpper(a), (a, i) => RZeroExtend<uint, ulong>(a[i + 2]));
    }

    // ------------------------------------------------------------------------------------------------------------
    // Loads and stores
    // ------------------------------------------------------------------------------------------------------------

    // Elements from the pool, followed by more of them, so that loads at any offset of the first vector are in bounds.
    private static T[] MemoryInputs<T>(int seed) where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        T[] first = Inputs<T>(seed);
        T[] second = Inputs<T>(seed + 7);
        T[] result = new T[first.Length * 2];
        first.CopyTo(result, 0);
        second.CopyTo(result, first.Length);
        return result;
    }

    private static bool Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    private static void TestLoad<T, R>(string name, LoadFn<T, R> body, LoadFn<T, R> inline, Func<T[], int, int, R> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged
    {
        for (int seed = 0; seed < SeedCount / 2; seed++)
        {
            T[] data = MemoryInputs<T>(seed);
            for (int offset = 0; offset < data.Length / 2; offset++)
            {
                fixed (T* p = &data[offset])
                {
                    string inputs = Format(data) + " + " + offset;
                    CheckVector($"{name}<{typeof(T).Name}>", body(p), i => reference(data, offset, i), inputs);
                    CheckVector($"{name}<{typeof(T).Name}>", inline(p), i => reference(data, offset, i), inputs);
                }
            }
        }
        Check($"{name}<{typeof(T).Name}>(null)", Throws<NullReferenceException>(() => inline(null)));
    }

    private static void TestLoadVector128<T>(LoadFn<T, T> body, LoadFn<T, T> inline) where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        => TestLoad("LoadVector128", body, inline, (data, offset, i) => data[offset + i]);

    private static void TestLoadScalarVector128<T>(LoadFn<T, T> body, LoadFn<T, T> inline) where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        => TestLoad("LoadScalarVector128", body, inline, (data, offset, i) => i == 0 ? data[offset] : default);

    private static void TestLoadScalarAndSplatVector128<T>(LoadFn<T, T> body, LoadFn<T, T> inline) where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        => TestLoad("LoadScalarAndSplatVector128", body, inline, (data, offset, i) => data[offset]);

    private static void TestLoadWideningVector128<T, R>(LoadFn<T, R> body, LoadFn<T, R> inline)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged, INumberBase<R>
        => TestLoad("LoadWideningVector128", body, inline, (data, offset, i) => RExtend<T, R>(data[offset + i]));

    private static void TestLoadScalarAndInsert<T>(LoadInsertFn<T> body, LoadInsertConstFn<T> first, LoadInsertConstFn<T> last)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        string name = $"LoadScalarAndInsert<{typeof(T).Name}>";
        for (int seed = 0; seed < SeedCount / 2; seed++)
        {
            T[] a = Inputs<T>(seed);
            T[] data = MemoryInputs<T>(seed + 3);
            int count = a.Length;
            for (int offset = 0; offset < count; offset++)
            {
                fixed (T* p = &data[offset])
                {
                    string inputs = Format(a) + ", " + Format(data) + " + " + offset;
                    for (int index = 0; index < count; index++)
                    {
                        CheckVector(name, body(p, ToVector(a), (byte)index), i => i == index ? data[offset] : a[i], inputs + ", " + index);
                    }
                    CheckVector(name, first(p, ToVector(a)), i => i == 0 ? data[offset] : a[i], inputs + ", first");
                    CheckVector(name, last(p, ToVector(a)), i => i == count - 1 ? data[offset] : a[i], inputs + ", last");
                }
            }
        }
        Check(name + "(null)", Throws<NullReferenceException>(() => first(null, default)));
        Check(name + " out of range", Throws<ArgumentOutOfRangeException>(() =>
        {
            T value = default;
            body(&value, default, (byte)Vector128<T>.Count);
        }));
    }

    private static void TestStore<T>(StoreFn<T> body, StoreFn<T> inline) where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        string name = $"Store<{typeof(T).Name}>";
        foreach (StoreFn<T> store in new[] { body, inline })
        {
            for (int seed = 0; seed < SeedCount / 2; seed++)
            {
                T[] a = Inputs<T>(seed);
                int count = a.Length;
                for (int offset = 0; offset < count; offset++)
                {
                    T[] memory = MemoryInputs<T>(seed + 5);
                    T[] original = (T[])memory.Clone();
                    fixed (T* p = &memory[offset])
                    {
                        store(p, ToVector(a));
                    }
                    bool ok = true;
                    for (int i = 0; i < memory.Length; i++)
                    {
                        ok &= Same(memory[i], (i >= offset && i < offset + count) ? a[i - offset] : original[i]);
                    }
                    Check($"{name}({Format(a)} + {offset}): got {Format(memory)}", ok);
                }
            }
        }
        Check(name + "(null)", Throws<NullReferenceException>(() => inline(null, default)));
    }

    private static void TestStoreSelectedScalar<T>(StoreLaneFn<T> body, StoreLaneConstFn<T> first, StoreLaneConstFn<T> last)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        string name = $"StoreSelectedScalar<{typeof(T).Name}>";
        for (int seed = 0; seed < SeedCount / 2; seed++)
        {
            T[] a = Inputs<T>(seed);
            int count = a.Length;
            for (int index = -2; index < count; index++)
            {
                T[] memory = MemoryInputs<T>(seed + 5);
                T[] original = (T[])memory.Clone();
                int element = index switch { -2 => 0, -1 => count - 1, _ => index };
                fixed (T* p = &memory[1])
                {
                    switch (index)
                    {
                        case -2:
                            first(p, ToVector(a));
                            break;
                        case -1:
                            last(p, ToVector(a));
                            break;
                        default:
                            body(p, ToVector(a), (byte)index);
                            break;
                    }
                }
                bool ok = true;
                for (int i = 0; i < memory.Length; i++)
                {
                    ok &= Same(memory[i], i == 1 ? a[element] : original[i]);
                }
                Check($"{name}({Format(a)}, {index}): got {Format(memory)}", ok);
            }
        }
        Check(name + "(null)", Throws<NullReferenceException>(() => first(null, default)));
        Check(name + " out of range", Throws<ArgumentOutOfRangeException>(() =>
        {
            T value = default;
            body(&value, default, (byte)Vector128<T>.Count);
        }));
    }

    private static void TestPackedSimdMemory()
    {
        TestLoadVector128<sbyte>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<byte>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<short>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<ushort>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<int>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<uint>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<long>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<ulong>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<float>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<double>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<nint>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));
        TestLoadVector128<nuint>(PackedSimd.LoadVector128, p => PackedSimd.LoadVector128(p));

        TestLoadScalarVector128<int>(PackedSimd.LoadScalarVector128, p => PackedSimd.LoadScalarVector128(p));
        TestLoadScalarVector128<uint>(PackedSimd.LoadScalarVector128, p => PackedSimd.LoadScalarVector128(p));
        TestLoadScalarVector128<long>(PackedSimd.LoadScalarVector128, p => PackedSimd.LoadScalarVector128(p));
        TestLoadScalarVector128<ulong>(PackedSimd.LoadScalarVector128, p => PackedSimd.LoadScalarVector128(p));
        TestLoadScalarVector128<float>(PackedSimd.LoadScalarVector128, p => PackedSimd.LoadScalarVector128(p));
        TestLoadScalarVector128<double>(PackedSimd.LoadScalarVector128, p => PackedSimd.LoadScalarVector128(p));
        TestLoadScalarVector128<nint>(PackedSimd.LoadScalarVector128, p => PackedSimd.LoadScalarVector128(p));
        TestLoadScalarVector128<nuint>(PackedSimd.LoadScalarVector128, p => PackedSimd.LoadScalarVector128(p));

        TestLoadScalarAndSplatVector128<sbyte>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<byte>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<short>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<ushort>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<int>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<uint>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<long>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<ulong>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<float>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<double>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<nint>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));
        TestLoadScalarAndSplatVector128<nuint>(PackedSimd.LoadScalarAndSplatVector128, p => PackedSimd.LoadScalarAndSplatVector128(p));

        TestLoadWideningVector128<sbyte, short>(PackedSimd.LoadWideningVector128, p => PackedSimd.LoadWideningVector128(p));
        TestLoadWideningVector128<byte, ushort>(PackedSimd.LoadWideningVector128, p => PackedSimd.LoadWideningVector128(p));
        TestLoadWideningVector128<short, int>(PackedSimd.LoadWideningVector128, p => PackedSimd.LoadWideningVector128(p));
        TestLoadWideningVector128<ushort, uint>(PackedSimd.LoadWideningVector128, p => PackedSimd.LoadWideningVector128(p));
        TestLoadWideningVector128<int, long>(PackedSimd.LoadWideningVector128, p => PackedSimd.LoadWideningVector128(p));
        TestLoadWideningVector128<uint, ulong>(PackedSimd.LoadWideningVector128, p => PackedSimd.LoadWideningVector128(p));

        TestLoadScalarAndInsert<sbyte>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 15));
        TestLoadScalarAndInsert<byte>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 15));
        TestLoadScalarAndInsert<short>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 7));
        TestLoadScalarAndInsert<ushort>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 7));
        TestLoadScalarAndInsert<int>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 3));
        TestLoadScalarAndInsert<uint>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 3));
        TestLoadScalarAndInsert<long>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 1));
        TestLoadScalarAndInsert<ulong>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 1));
        TestLoadScalarAndInsert<float>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 3));
        TestLoadScalarAndInsert<double>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 1));
        TestLoadScalarAndInsert<nint>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 3));
        TestLoadScalarAndInsert<nuint>(PackedSimd.LoadScalarAndInsert, (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 0), (p, v) => PackedSimd.LoadScalarAndInsert(p, v, 3));

        TestStore<sbyte>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<byte>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<short>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<ushort>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<int>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<uint>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<long>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<ulong>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<float>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<double>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<nint>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));
        TestStore<nuint>(PackedSimd.Store, (p, v) => PackedSimd.Store(p, v));

        TestStoreSelectedScalar<sbyte>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 15));
        TestStoreSelectedScalar<byte>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 15));
        TestStoreSelectedScalar<short>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 7));
        TestStoreSelectedScalar<ushort>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 7));
        TestStoreSelectedScalar<int>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 3));
        TestStoreSelectedScalar<uint>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 3));
        TestStoreSelectedScalar<long>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 1));
        TestStoreSelectedScalar<ulong>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 1));
        TestStoreSelectedScalar<float>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 3));
        TestStoreSelectedScalar<double>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 1));
        TestStoreSelectedScalar<nint>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 3));
        TestStoreSelectedScalar<nuint>(PackedSimd.StoreSelectedScalar, (p, v) => PackedSimd.StoreSelectedScalar(p, v, 0), (p, v) => PackedSimd.StoreSelectedScalar(p, v, 3));
    }
}
