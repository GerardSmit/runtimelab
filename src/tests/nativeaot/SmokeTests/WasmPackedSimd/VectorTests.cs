// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Numerics;
using System.Runtime.Intrinsics;

// Tests the cross-platform Vector128 APIs that the compiler implements with PackedSimd operations.
public static unsafe partial class Program
{
    private static void TestVectorApis()
    {
        Section("VectorApis");
        VectorApis<sbyte>();
        VectorApis<byte>();
        VectorApis<short>();
        VectorApis<ushort>();
        VectorApis<int>();
        VectorApis<uint>();
        VectorApis<long>();
        VectorApis<ulong>();
        VectorApis<float>();
        VectorApis<double>();
        VectorApis<nint>();
        VectorApis<nuint>();

        Section("VectorShuffle");
        TestVectorShuffle();
        Section("VectorNarrowAndWiden");
        TestVectorNarrowAndWiden();
        Section("VectorConversions");
        TestVectorConversions();
        Section("VectorFloatingPoint");
        TestVectorFloatingPoint();
    }

    private static T RSum<T>(T[] a) where T : INumberBase<T>
    {
        // The grouping of the accelerated implementation, which matters for floating point.
        if (a.Length == 4 && IsFloating<T>())
        {
            return (a[0] + a[1]) + (a[2] + a[3]);
        }
        T sum = T.Zero;
        foreach (T value in a)
        {
            sum += value;
        }
        return sum;
    }

    private static T RAbsWrapping<T>(T x) where T : INumberBase<T> => T.IsNegative(x) ? -x : x;
    private static T RAddSatWide<T>(T x, T y) where T : INumberBase<T> => T.CreateSaturating(Int128.CreateTruncating(x) + Int128.CreateTruncating(y));
    private static T RSubSatWide<T>(T x, T y) where T : INumberBase<T> => T.CreateSaturating(Int128.CreateTruncating(x) - Int128.CreateTruncating(y));

    private static void VectorApis<T>() where T : unmanaged, INumber<T>, IMinMaxValue<T>
    {
        string type = typeof(T).Name;
        bool isFloating = IsFloating<T>();

        Binary<T>("Vector128.Multiply", (a, b) => a * b, (a, b) => Vector128.Multiply(a, b), RMul);
        Binary<T>("Vector128.Min", (a, b) => Vector128.Min(a, b), (a, b) => Vector128.Min(Opaque(a), b), RMin);
        Binary<T>("Vector128.Max", (a, b) => Vector128.Max(a, b), (a, b) => Vector128.Max(Opaque(a), b), RMax);
        Binary<T>("Vector128.MinNumber", (a, b) => Vector128.MinNumber(a, b), (a, b) => Vector128.MinNumber(Opaque(a), b), T.MinNumber);
        Binary<T>("Vector128.MaxNumber", (a, b) => Vector128.MaxNumber(a, b), (a, b) => Vector128.MaxNumber(Opaque(a), b), T.MaxNumber);
        Binary<T>("Vector128.MinMagnitude", (a, b) => Vector128.MinMagnitude(a, b), (a, b) => Vector128.MinMagnitude(Opaque(a), b), T.MinMagnitude);
        Binary<T>("Vector128.MaxMagnitude", (a, b) => Vector128.MaxMagnitude(a, b), (a, b) => Vector128.MaxMagnitude(Opaque(a), b), T.MaxMagnitude);
        Binary<T>("Vector128.MinMagnitudeNumber", (a, b) => Vector128.MinMagnitudeNumber(a, b), (a, b) => Vector128.MinMagnitudeNumber(Opaque(a), b), T.MinMagnitudeNumber);
        Binary<T>("Vector128.MaxMagnitudeNumber", (a, b) => Vector128.MaxMagnitudeNumber(a, b), (a, b) => Vector128.MaxMagnitudeNumber(Opaque(a), b), T.MaxMagnitudeNumber);
        Unary<T>("Vector128.Abs", a => Vector128.Abs(a), a => Vector128.Abs(Opaque(a)), RAbsWrapping);
        Reduce<T, uint>("Vector128.ExtractMostSignificantBits", a => Vector128.ExtractMostSignificantBits(a), a => a.ExtractMostSignificantBits(), a => (uint)RBitmask(a));
        Reduce<T, T>("Vector128.Sum", a => Vector128.Sum(a), a => Vector128.Sum(Opaque(a)), RSum);
        Binary<T, T>("Vector128.Dot", (a, b) => Vector128.Create(Vector128.Dot(a, b)), (a, b) => Vector128.Create(Vector128.Dot(Opaque(a), b)),
                     (a, b, i) => DotReference(a, b));

        if (!isFloating)
        {
            Binary<T>("Vector128.MinNative", (a, b) => Vector128.MinNative(a, b), (a, b) => Vector128.MinNative(Opaque(a), b), RMin);
            Binary<T>("Vector128.MaxNative", (a, b) => Vector128.MaxNative(a, b), (a, b) => Vector128.MaxNative(Opaque(a), b), RMax);
            Binary<T>("Vector128.AddSaturate", (a, b) => Vector128.AddSaturate(a, b), (a, b) => Vector128.AddSaturate(Opaque(a), b), RAddSatWide);
            Binary<T>("Vector128.SubtractSaturate", (a, b) => Vector128.SubtractSaturate(a, b), (a, b) => Vector128.SubtractSaturate(Opaque(a), b), RSubSatWide);
            Shift<T>("Vector128 <<", (a, c) => a << c, (a, c) => Opaque(a) << c, RShl);
            Shift<T>("Vector128 >>", (a, c) => a >> c, (a, c) => Opaque(a) >> c, T.IsNegative(T.MinValue) ? RSra : RSrl);
            Shift<T>("Vector128 >>>", (a, c) => a >>> c, (a, c) => Opaque(a) >>> c, RSrl);
            Unary<T>("Vector128 << 3", a => a << 3, a => Opaque(a) << 3, x => RShl(x, 3));
            Unary<T>("Vector128 >> 5", a => a >> 5, a => Opaque(a) >> 5, T.IsNegative(T.MinValue) ? x => RSra(x, 5) : x => RSrl(x, 5));
            Unary<T>("Vector128 >>> 7", a => a >>> 7, a => Opaque(a) >>> 7, x => RSrl(x, 7));
        }
        else
        {
            // Fused or not.
            for (int seed = 0; seed < SeedCount; seed++)
            {
                T[] a = Inputs<T>(seed), b = Inputs<T>(seed + 1), c = Inputs<T>(seed + 2);
                T[] result = typeof(T) == typeof(float)
                    ? ToArray(Vector128.MultiplyAddEstimate(ToVector(a).As<T, float>(), ToVector(b).As<T, float>(), ToVector(c).As<T, float>()).As<float, T>())
                    : ToArray(Vector128.MultiplyAddEstimate(ToVector(a).As<T, double>(), ToVector(b).As<T, double>(), ToVector(c).As<T, double>()).As<double, T>());
                for (int i = 0; i < a.Length; i++)
                {
                    T unfused = a[i] * b[i] + c[i];
                    T fused = T.CreateTruncating(Math.FusedMultiplyAdd(double.CreateTruncating(a[i]), double.CreateTruncating(b[i]), double.CreateTruncating(c[i])));
                    bool ok = Same(result[i], unfused) || (typeof(T) == typeof(float) && Same(result[i], fused));
                    if (typeof(T) == typeof(double))
                    {
                        ok |= Same(result[i], T.CreateTruncating(Math.FusedMultiplyAdd(double.CreateTruncating(a[i]), double.CreateTruncating(b[i]), double.CreateTruncating(c[i]))));
                    }
                    Check($"Vector128.MultiplyAddEstimate<{type}>({a[i]}, {b[i]}, {c[i]}): got {result[i]}, expected {unfused}", ok);
                }
            }
        }
    }

    private static T DotReference<T>(T[] a, T[] b) where T : INumberBase<T>
    {
        T[] products = new T[a.Length];
        for (int j = 0; j < a.Length; j++)
        {
            products[j] = a[j] * b[j];
        }
        return RSum(products);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Shuffle
    // ------------------------------------------------------------------------------------------------------------

    private static void TestShuffle<T, I>(Func<Vector128<T>, Vector128<I>, Vector128<T>> shuffle, Func<Vector128<T>, Vector128<T>> constant,
                                          int[] constantIndices)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where I : unmanaged, INumberBase<I>
    {
        int count = Vector128<T>.Count;
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            I[] indices = new I[count];
            for (int i = 0; i < count; i++)
            {
                indices[i] = I.CreateTruncating(seed < 6 ? (i * 5 + seed) % count : (i * 7 + seed * 3) % (count + 3) - 1);
            }
            string inputs = Format(a) + ", " + Format(indices);
            CheckVector("Vector128.Shuffle", shuffle(ToVector(a), ToVector(indices)),
                        i => ulong.CreateTruncating(indices[i]) < (ulong)count ? a[int.CreateTruncating(indices[i])] : default, inputs);
            CheckVector("Vector128.Shuffle(constant)", constant(ToVector(a)),
                        i => (uint)constantIndices[i] < (uint)count ? a[constantIndices[i]] : default, Format(a));
        }
    }

    private static void TestVectorShuffle()
    {
        TestShuffle<sbyte, sbyte>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, (sbyte)0)),
                                  [15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0]);
        TestShuffle<byte, byte>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(0, 2, 4, 6, 8, 10, 12, 14, 1, 3, 5, 7, 9, 11, 13, (byte)40)),
                                [0, 2, 4, 6, 8, 10, 12, 14, 1, 3, 5, 7, 9, 11, 13, 40]);
        TestShuffle<short, short>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(7, 0, 6, 1, 5, 2, 4, (short)3)), [7, 0, 6, 1, 5, 2, 4, 3]);
        TestShuffle<ushort, ushort>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(1, 1, 1, 1, 9, 9, 0, (ushort)0)), [1, 1, 1, 1, 9, 9, 0, 0]);
        TestShuffle<int, int>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(3, 2, 1, 0)), [3, 2, 1, 0]);
        TestShuffle<uint, uint>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(2u, 4u, 0u, 1u)), [2, 4, 0, 1]);
        TestShuffle<long, long>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(1L, 0L)), [1, 0]);
        TestShuffle<ulong, ulong>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(1UL, 1UL)), [1, 1]);
        TestShuffle<float, int>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(0, 0, 3, 2)), [0, 0, 3, 2]);
        TestShuffle<double, long>((v, i) => Vector128.Shuffle(v, i), v => Vector128.Shuffle(v, Vector128.Create(1L, 0L)), [1, 0]);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Narrowing, widening and conversions
    // ------------------------------------------------------------------------------------------------------------

    private static void TestNarrow<T, R>(Func<Vector128<T>, Vector128<T>, Vector128<R>> narrow, Func<Vector128<T>, Vector128<T>, Vector128<R>> narrowSaturate)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged, INumberBase<R>
    {
        int count = Vector128<T>.Count;
        Binary<T, R>("Vector128.Narrow", narrow, (a, b) => narrow(Opaque(a), b), (a, b, i) => R.CreateTruncating(i < count ? a[i] : b[i - count]));
        Binary<T, R>("Vector128.NarrowWithSaturation", narrowSaturate, (a, b) => narrowSaturate(Opaque(a), b),
                     (a, b, i) => R.CreateSaturating(i < count ? a[i] : b[i - count]));
    }

    private static void TestWiden<T, R>(Func<Vector128<T>, Vector128<R>> lower, Func<Vector128<T>, Vector128<R>> upper)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged, INumberBase<R>
    {
        int half = Vector128<T>.Count / 2;
        Unary<T, R>("Vector128.WidenLower", lower, a => lower(Opaque(a)), (a, i) => R.CreateTruncating(a[i]));
        Unary<T, R>("Vector128.WidenUpper", upper, a => upper(Opaque(a)), (a, i) => R.CreateTruncating(a[i + half]));
    }

    private static void TestVectorNarrowAndWiden()
    {
        TestNarrow<short, sbyte>(Vector128.Narrow, Vector128.NarrowWithSaturation);
        TestNarrow<ushort, byte>(Vector128.Narrow, Vector128.NarrowWithSaturation);
        TestNarrow<int, short>(Vector128.Narrow, Vector128.NarrowWithSaturation);
        TestNarrow<uint, ushort>(Vector128.Narrow, Vector128.NarrowWithSaturation);
        TestNarrow<long, int>(Vector128.Narrow, Vector128.NarrowWithSaturation);
        TestNarrow<ulong, uint>(Vector128.Narrow, Vector128.NarrowWithSaturation);
        TestNarrow<double, float>(Vector128.Narrow, Vector128.NarrowWithSaturation);

        TestWiden<sbyte, short>(Vector128.WidenLower, Vector128.WidenUpper);
        TestWiden<byte, ushort>(Vector128.WidenLower, Vector128.WidenUpper);
        TestWiden<short, int>(Vector128.WidenLower, Vector128.WidenUpper);
        TestWiden<ushort, uint>(Vector128.WidenLower, Vector128.WidenUpper);
        TestWiden<int, long>(Vector128.WidenLower, Vector128.WidenUpper);
        TestWiden<uint, ulong>(Vector128.WidenLower, Vector128.WidenUpper);
        TestWiden<float, double>(Vector128.WidenLower, Vector128.WidenUpper);
    }

    private static void TestVectorConversions()
    {
        Unary<int, float>("Vector128.ConvertToSingle", Vector128.ConvertToSingle, a => Vector128.ConvertToSingle(Opaque(a)), (a, i) => a[i]);
        Unary<uint, float>("Vector128.ConvertToSingle", Vector128.ConvertToSingle, a => Vector128.ConvertToSingle(Opaque(a)), (a, i) => a[i]);
        Unary<long, double>("Vector128.ConvertToDouble", Vector128.ConvertToDouble, a => Vector128.ConvertToDouble(Opaque(a)), (a, i) => a[i]);
        Unary<ulong, double>("Vector128.ConvertToDouble", Vector128.ConvertToDouble, a => Vector128.ConvertToDouble(Opaque(a)), (a, i) => a[i]);
        Unary<float, int>("Vector128.ConvertToInt32", Vector128.ConvertToInt32, a => Vector128.ConvertToInt32(Opaque(a)), (a, i) => RSatInt32(a[i]));
        Unary<float, uint>("Vector128.ConvertToUInt32", Vector128.ConvertToUInt32, a => Vector128.ConvertToUInt32(Opaque(a)), (a, i) => RSatUInt32(a[i]));
        Unary<double, long>("Vector128.ConvertToInt64", Vector128.ConvertToInt64, a => Vector128.ConvertToInt64(Opaque(a)), (a, i) => long.CreateSaturating(a[i]));
        Unary<double, ulong>("Vector128.ConvertToUInt64", Vector128.ConvertToUInt64, a => Vector128.ConvertToUInt64(Opaque(a)), (a, i) => ulong.CreateSaturating(a[i]));

        // The native conversions are only specified for values in range.
        for (int seed = 0; seed < SeedCount; seed++)
        {
            float[] a = Array.ConvertAll(Inputs<float>(seed), x => float.IsFinite(x) && Math.Abs(x) < 1e9f ? x : 12.75f);
            CheckVector("Vector128.ConvertToInt32Native", Vector128.ConvertToInt32Native(ToVector(a)), i => (int)a[i], Format(a));
            float[] b = Array.ConvertAll(a, Math.Abs);
            CheckVector("Vector128.ConvertToUInt32Native", Vector128.ConvertToUInt32Native(ToVector(b)), i => (uint)b[i], Format(b));
        }
    }

    private static void TestVectorFloatingPoint()
    {
        Unary<float>("Vector128.Ceiling", Vector128.Ceiling, a => Vector128.Ceiling(Opaque(a)), MathF.Ceiling);
        Unary<double>("Vector128.Ceiling", Vector128.Ceiling, a => Vector128.Ceiling(Opaque(a)), Math.Ceiling);
        Unary<float>("Vector128.Floor", Vector128.Floor, a => Vector128.Floor(Opaque(a)), MathF.Floor);
        Unary<double>("Vector128.Floor", Vector128.Floor, a => Vector128.Floor(Opaque(a)), Math.Floor);
        Unary<float>("Vector128.Round", Vector128.Round, a => Vector128.Round(Opaque(a)), MathF.Round);
        Unary<double>("Vector128.Round", Vector128.Round, a => Vector128.Round(Opaque(a)), Math.Round);
        Unary<float>("Vector128.Truncate", Vector128.Truncate, a => Vector128.Truncate(Opaque(a)), MathF.Truncate);
        Unary<double>("Vector128.Truncate", Vector128.Truncate, a => Vector128.Truncate(Opaque(a)), Math.Truncate);
        Unary<float>("Vector128.Sqrt", Vector128.Sqrt, a => Vector128.Sqrt(Opaque(a)), MathF.Sqrt);
        Unary<double>("Vector128.Sqrt", Vector128.Sqrt, a => Vector128.Sqrt(Opaque(a)), Math.Sqrt);
        Binary<float>("Vector128.Divide", Vector128.Divide, (a, b) => a / b, RDiv);
        Binary<double>("Vector128.Divide", Vector128.Divide, (a, b) => a / b, RDiv);
    }
}
