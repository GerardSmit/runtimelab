// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

// Tests the bit counting operations (Wasm clz/ctz/popcnt), Vector<T> and the remaining Vector128 APIs.
public static unsafe partial class Program
{
    private static void TestExtended()
    {
        Section("BitOperations");
        TestBitOperations();

        Section("VectorT");
        Check("Vector.IsHardwareAccelerated", Vector.IsHardwareAccelerated);
        VectorTApis<sbyte>();
        VectorTApis<byte>();
        VectorTApis<short>();
        VectorTApis<ushort>();
        VectorTApis<int>();
        VectorTApis<uint>();
        VectorTApis<long>();
        VectorTApis<ulong>();
        VectorTApis<float>();
        VectorTApis<double>();
        VectorTApis<nint>();
        VectorTApis<nuint>();
        TestVectorTConversions();

        Section("Vector128Extended");
        Vector128Extended<sbyte>();
        Vector128Extended<byte>();
        Vector128Extended<short>();
        Vector128Extended<ushort>();
        Vector128Extended<int>();
        Vector128Extended<uint>();
        Vector128Extended<long>();
        Vector128Extended<ulong>();
        Vector128Extended<float>();
        Vector128Extended<double>();
        Vector128Extended<nint>();
        Vector128Extended<nuint>();
    }

    // ------------------------------------------------------------------------------------------------------------
    // BitOperations and the integer LeadingZeroCount/TrailingZeroCount/PopCount APIs
    // ------------------------------------------------------------------------------------------------------------

    private static int RLzcnt(ulong value, int bits)
    {
        int count = 0;
        for (int i = bits - 1; i >= 0 && ((value >> i) & 1) == 0; i--)
        {
            count++;
        }
        return count;
    }

    private static int RTzcnt(ulong value, int bits)
    {
        int count = 0;
        for (int i = 0; i < bits && ((value >> i) & 1) == 0; i++)
        {
            count++;
        }
        return count;
    }

    private static int RPopcnt(ulong value)
    {
        int count = 0;
        for (; value != 0; value &= value - 1)
        {
            count++;
        }
        return count;
    }

    private static void TestBitOperations()
    {
        ulong[] values = [0, 1, 2, 3, 6, 0x80, 0x100, 0x8000, 0x10000, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0x12345678, 0x100000000,
                          0x8000000000000000, 0xFFFFFFFFFFFFFFFF, 0x0123456789ABCDEF, 0x00F0000000000000, 0xFFFF0000FFFF0000];

        foreach (ulong value in values)
        {
            uint u32 = Opaque((uint)value);
            ulong u64 = Opaque(value);
            string inputs = "0x" + value.ToString("X");

            CheckScalar("BitOperations.LeadingZeroCount(uint)", BitOperations.LeadingZeroCount(u32), RLzcnt(u32, 32), inputs);
            CheckScalar("BitOperations.LeadingZeroCount(ulong)", BitOperations.LeadingZeroCount(u64), RLzcnt(u64, 64), inputs);
            CheckScalar("BitOperations.TrailingZeroCount(uint)", BitOperations.TrailingZeroCount(u32), RTzcnt(u32, 32), inputs);
            CheckScalar("BitOperations.TrailingZeroCount(int)", BitOperations.TrailingZeroCount((int)u32), RTzcnt(u32, 32), inputs);
            CheckScalar("BitOperations.TrailingZeroCount(ulong)", BitOperations.TrailingZeroCount(u64), RTzcnt(u64, 64), inputs);
            CheckScalar("BitOperations.TrailingZeroCount(long)", BitOperations.TrailingZeroCount((long)u64), RTzcnt(u64, 64), inputs);
            CheckScalar("BitOperations.PopCount(uint)", BitOperations.PopCount(u32), RPopcnt(u32), inputs);
            CheckScalar("BitOperations.PopCount(ulong)", BitOperations.PopCount(u64), RPopcnt(u64), inputs);
            CheckScalar("BitOperations.Log2(uint)", BitOperations.Log2(u32), u32 == 0 ? 0 : 31 - RLzcnt(u32, 32), inputs);
            CheckScalar("BitOperations.Log2(ulong)", BitOperations.Log2(u64), u64 == 0 ? 0 : 63 - RLzcnt(u64, 64), inputs);
            CheckScalar("BitOperations.LeadingZeroCount(nuint)", BitOperations.LeadingZeroCount((nuint)u32), RLzcnt(u32, 32), inputs);
            CheckScalar("BitOperations.TrailingZeroCount(nuint)", BitOperations.TrailingZeroCount((nuint)u32), RTzcnt(u32, 32), inputs);
            CheckScalar("BitOperations.PopCount(nuint)", BitOperations.PopCount((nuint)u32), RPopcnt(u32), inputs);
            CheckScalar("BitOperations.IsPow2(ulong)", BitOperations.IsPow2(u64), RPopcnt(u64) == 1, inputs);
            CheckScalar("BitOperations.RoundUpToPowerOf2(uint)", BitOperations.RoundUpToPowerOf2(u32),
                        u32 == 0 || u32 > 0x80000000 ? 0 : 1u << (32 - RLzcnt(u32 - 1, 32)) % 32, inputs);

            // The generic math APIs keep the operand type.
            CheckScalar("int.LeadingZeroCount", int.LeadingZeroCount((int)u32), RLzcnt(u32, 32), inputs);
            CheckScalar("uint.TrailingZeroCount", uint.TrailingZeroCount(u32), (uint)RTzcnt(u32, 32), inputs);
            CheckScalar("long.PopCount", long.PopCount((long)u64), RPopcnt(u64), inputs);
            CheckScalar("ulong.LeadingZeroCount", ulong.LeadingZeroCount(u64), (ulong)RLzcnt(u64, 64), inputs);
            CheckScalar("long.TrailingZeroCount", long.TrailingZeroCount((long)u64), RTzcnt(u64, 64), inputs);
            CheckScalar("short.LeadingZeroCount", short.LeadingZeroCount((short)u32), (short)RLzcnt((ushort)u32, 16), inputs);
            CheckScalar("byte.TrailingZeroCount", byte.TrailingZeroCount((byte)u32), (byte)RTzcnt((byte)u32, 8), inputs);
            CheckScalar("ushort.PopCount", ushort.PopCount((ushort)u32), (ushort)RPopcnt((ushort)u32), inputs);
        }

        // Constant operands are folded by the compiler.
        CheckScalar("BitOperations.LeadingZeroCount(constant)", BitOperations.LeadingZeroCount(0x00F00000u), 8, "0x00F00000");
        CheckScalar("BitOperations.TrailingZeroCount(constant)", BitOperations.TrailingZeroCount(0UL), 64, "0");
    }

    // ------------------------------------------------------------------------------------------------------------
    // Vector<T>
    // ------------------------------------------------------------------------------------------------------------

    private static T[] ToArray<T>(Vector<T> vector)
    {
        T[] result = new T[Vector<T>.Count];
        vector.CopyTo(result);
        return result;
    }

    private static void CheckVectorT<T>(string name, Vector<T> actual, Func<int, T> expected, string inputs) where T : unmanaged
    {
        CheckVector(name, ToVector(ToArray(actual)), expected, inputs);
    }

    private static void VUnary<T, R>(string name, Func<Vector<T>, Vector<R>> operation, Func<T[], int, R> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged
    {
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            CheckVectorT("Vector." + name, operation(new Vector<T>(a)), i => reference(a, i), Format(a));
        }
    }

    private static void VBinary<T, R>(string name, Func<Vector<T>, Vector<T>, Vector<R>> operation, Func<T[], T[], int, R> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged
    {
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            T[] b = Inputs<T>(seed * 3 + 5);
            CheckVectorT("Vector." + name, operation(new Vector<T>(a), new Vector<T>(b)), i => reference(a, b, i), Format(a) + ", " + Format(b));
        }
    }

    private static void VScalar<T, R>(string name, Func<Vector<T>, Vector<T>, R> operation, Func<T[], T[], R> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged
    {
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            T[] b = seed % 4 == 0 ? a : Inputs<T>(seed * 3 + 5);
            CheckScalar($"Vector.{name}<{typeof(T).Name}>", operation(new Vector<T>(a), new Vector<T>(b)), reference(a, b), Format(a) + ", " + Format(b));
        }
    }

    private static void VectorTApis<T>() where T : unmanaged, INumber<T>, IMinMaxValue<T>
    {
        bool isFloating = IsFloating<T>();
        Check($"Vector<{typeof(T).Name}>.Count", Vector<T>.Count == 16 / sizeof(T));

        VBinary<T, T>("op_Addition", (a, b) => a + b, (a, b, i) => RAdd(a[i], b[i]));
        VBinary<T, T>("op_Subtraction", (a, b) => a - b, (a, b, i) => RSub(a[i], b[i]));
        VBinary<T, T>("op_Multiply", (a, b) => a * b, (a, b, i) => RMul(a[i], b[i]));
        VBinary<T, T>("op_BitwiseAnd", (a, b) => a & b, (a, b, i) => RAnd(a[i], b[i]));
        VBinary<T, T>("op_BitwiseOr", (a, b) => a | b, (a, b, i) => ROr(a[i], b[i]));
        VBinary<T, T>("op_ExclusiveOr", (a, b) => a ^ b, (a, b, i) => RXor(a[i], b[i]));
        VBinary<T, T>("AndNot", Vector.AndNot, (a, b, i) => RAndNot(a[i], b[i]));
        VUnary<T, T>("op_OnesComplement", a => ~a, (a, i) => RNot(a[i]));
        VUnary<T, T>("op_UnaryNegation", a => -a, (a, i) => RNeg(a[i]));
        VBinary<T, T>("Min", Vector.Min, (a, b, i) => RMin(a[i], b[i]));
        VBinary<T, T>("Max", Vector.Max, (a, b, i) => RMax(a[i], b[i]));
        VUnary<T, T>("Abs", Vector.Abs, (a, i) => RAbsWrapping(a[i]));
        // ConditionalSelect(condition, left, right) = (left & condition) | (right & ~condition).
        VBinary<T, T>("ConditionalSelect", (a, b) => Vector.ConditionalSelect(a, b, ~a), (a, b, i) => RSelect(b[i], RNot(a[i]), a[i]));
        VBinary<T, T>("ConditionalSelect(b)", (a, b) => Vector.ConditionalSelect(b, a, Opaque(~b)), (a, b, i) => RSelect(a[i], RNot(b[i]), b[i]));
        VBinary<T, T>("ConditionalSelect(xor)", (a, b) => Vector.ConditionalSelect(a ^ b, a, b), (a, b, i) => RSelect(a[i], b[i], RXor(a[i], b[i])));
        VBinary<T, T>("Equals", Vector.Equals, (a, b, i) => Mask<T>(a[i] == b[i]));
        VBinary<T, T>("LessThan", Vector.LessThan, (a, b, i) => Mask<T>(a[i] < b[i]));
        VBinary<T, T>("LessThanOrEqual", Vector.LessThanOrEqual, (a, b, i) => Mask<T>(a[i] <= b[i]));
        VBinary<T, T>("GreaterThan", Vector.GreaterThan, (a, b, i) => Mask<T>(a[i] > b[i]));
        VBinary<T, T>("GreaterThanOrEqual", Vector.GreaterThanOrEqual, (a, b, i) => Mask<T>(a[i] >= b[i]));
        VScalar<T, bool>("op_Equality", (a, b) => a == b, (a, b) => Array.TrueForAll(Indices(a), i => a[i] == b[i]));
        VScalar<T, bool>("EqualsAny", Vector.EqualsAny, (a, b) => Array.Exists(Indices(a), i => a[i] == b[i]));
        VScalar<T, bool>("LessThanAll", Vector.LessThanAll, (a, b) => Array.TrueForAll(Indices(a), i => a[i] < b[i]));
        VScalar<T, T>("Dot", Vector.Dot, DotReference);
        VScalar<T, T>("Sum", (a, b) => Vector.Sum(a), (a, b) => RSum(a));
        VUnary<T, T>("IsNaN", Vector.IsNaN, (a, i) => Mask<T>(T.IsNaN(a[i])));
        VUnary<T, T>("IsNegative", Vector.IsNegative, (a, i) => Mask<T>(T.IsNegative(a[i])));
        VUnary<T, T>("IsZero", Vector.IsZero, (a, i) => Mask<T>(T.IsZero(a[i])));

        // Construction and element access.
        for (int seed = 0; seed < 4; seed++)
        {
            T[] a = Inputs<T>(seed);
            T value = Opaque(a[0]);
            CheckVectorT("Vector<T>(T)", new Vector<T>(value), i => value, value.ToString()!);
            CheckVectorT("Vector<T>(ReadOnlySpan<T>)", new Vector<T>(new ReadOnlySpan<T>(a)), i => a[i], Format(a));
            Vector<T> vector = new Vector<T>(a);
            for (int i = 0; i < Vector<T>.Count; i++)
            {
                Check($"Vector<{typeof(T).Name}>[{i}]", Same(vector[Opaque(i)], a[i]));
            }
            CheckVectorT("Vector.As", Vector.As<T, byte>(vector).As<byte, T>(), i => a[i], Format(a));
            CheckVectorT("Vector.AsVector128", Vector128.AsVector(Vector128.AsVector128(vector)), i => a[i], Format(a));
        }
        CheckVectorT("Vector<T>.Indices", Vector<T>.Indices, i => T.CreateTruncating(i), "");
        CheckVectorT("Vector<T>.One", Vector<T>.One, i => T.One, "");
        CheckVectorT("Vector<T>.AllBitsSet", Vector<T>.AllBitsSet, i => FromBits<T>(ulong.MaxValue), "");

        if (isFloating)
        {
            VBinary<T, T>("op_Division", (a, b) => a / b, (a, b, i) => RDiv(a[i], b[i]));
            VUnary<T, T>("SquareRoot", Vector.SquareRoot, (a, i) => T.CreateTruncating(Math.Sqrt(double.CreateTruncating(a[i]))));
            VUnary<T, T>("Floor", a => typeof(T) == typeof(float) ? Vector.Floor(a.As<T, float>()).As<float, T>() : Vector.Floor(a.As<T, double>()).As<double, T>(),
                         (a, i) => T.CreateTruncating(Math.Floor(double.CreateTruncating(a[i]))));
        }
        else
        {
            VUnary<T, T>("op_LeftShift", a => a << Opaque(3), (a, i) => RShl(a[i], 3));
            VUnary<T, T>("op_RightShift", a => a >> Opaque(5), (a, i) => T.IsNegative(T.MinValue) ? RSra(a[i], 5) : RSrl(a[i], 5));
            VUnary<T, T>("op_UnsignedRightShift", a => a >>> Opaque(7), (a, i) => RSrl(a[i], 7));
        }
    }

    private static T RFusedMultiplyAdd<T>(T x, T y, T z) where T : INumberBase<T> => typeof(T) == typeof(float)
        ? (T)(object)MathF.FusedMultiplyAdd((float)(object)x, (float)(object)y, (float)(object)z)
        : (T)(object)Math.FusedMultiplyAdd((double)(object)x, (double)(object)y, (double)(object)z);

    private static int[] Indices<T>(T[] array)
    {
        int[] result = new int[array.Length];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = i;
        }
        return result;
    }

    private static void TestVectorTConversions()
    {
        VUnary<int, float>("ConvertToSingle", Vector.ConvertToSingle, (a, i) => a[i]);
        VUnary<float, int>("ConvertToInt32", Vector.ConvertToInt32, (a, i) => RSatInt32(a[i]));
        VBinary<int, short>("Narrow", Vector.Narrow, (a, b, i) => (short)(i < 4 ? a[i] : b[i - 4]));
        VBinary<ushort, byte>("Narrow", Vector.Narrow, (a, b, i) => (byte)(i < 8 ? a[i] : b[i - 8]));
        VBinary<double, float>("Narrow", Vector.Narrow, (a, b, i) => (float)(i < 2 ? a[i] : b[i - 2]));
        for (int seed = 0; seed < SeedCount; seed++)
        {
            sbyte[] a = Inputs<sbyte>(seed);
            Vector.Widen(new Vector<sbyte>(a), out Vector<short> low, out Vector<short> high);
            CheckVectorT("Vector.Widen(lower)", low, i => a[i], Format(a));
            CheckVectorT("Vector.Widen(upper)", high, i => a[i + 8], Format(a));
            float[] f = Inputs<float>(seed);
            Vector.Widen(new Vector<float>(f), out Vector<double> flow, out Vector<double> fhigh);
            CheckVectorT("Vector.Widen(lower)", flow, i => f[i], Format(f));
            CheckVectorT("Vector.Widen(upper)", fhigh, i => f[i + 2], Format(f));
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The remaining Vector128 APIs
    // ------------------------------------------------------------------------------------------------------------

    private static void Vector128Extended<T>() where T : unmanaged, INumber<T>, IMinMaxValue<T>
    {
        int count = Vector128<T>.Count;
        int half = count / 2;

        Unary<T, T>("Vector128.IsNaN", Vector128.IsNaN, a => Vector128.IsNaN(Opaque(a)), (a, i) => Mask<T>(T.IsNaN(a[i])));
        Unary<T, T>("Vector128.IsNegative", Vector128.IsNegative, a => Vector128.IsNegative(Opaque(a)), (a, i) => Mask<T>(T.IsNegative(a[i])));
        Unary<T, T>("Vector128.IsPositive", Vector128.IsPositive, a => Vector128.IsPositive(Opaque(a)), (a, i) => Mask<T>(T.IsPositive(a[i])));
        Unary<T, T>("Vector128.IsZero", Vector128.IsZero, a => Vector128.IsZero(Opaque(a)), (a, i) => Mask<T>(T.IsZero(a[i])));
        Unary<T, T>("Vector128.IsFinite", Vector128.IsFinite, a => Vector128.IsFinite(Opaque(a)), (a, i) => Mask<T>(T.IsFinite(a[i])));
        Unary<T, T>("Vector128.IsInfinity", Vector128.IsInfinity, a => Vector128.IsInfinity(Opaque(a)), (a, i) => Mask<T>(T.IsInfinity(a[i])));
        Unary<T, T>("Vector128.IsNegativeInfinity", Vector128.IsNegativeInfinity, a => Vector128.IsNegativeInfinity(Opaque(a)), (a, i) => Mask<T>(T.IsNegativeInfinity(a[i])));
        Unary<T, T>("Vector128.IsPositiveInfinity", Vector128.IsPositiveInfinity, a => Vector128.IsPositiveInfinity(Opaque(a)), (a, i) => Mask<T>(T.IsPositiveInfinity(a[i])));
        Unary<T, T>("Vector128.IsNormal", Vector128.IsNormal, a => Vector128.IsNormal(Opaque(a)), (a, i) => Mask<T>(T.IsNormal(a[i])));
        Unary<T, T>("Vector128.IsSubnormal", Vector128.IsSubnormal, a => Vector128.IsSubnormal(Opaque(a)), (a, i) => Mask<T>(T.IsSubnormal(a[i])));
        Unary<T, T>("Vector128.IsInteger", Vector128.IsInteger, a => Vector128.IsInteger(Opaque(a)), (a, i) => Mask<T>(T.IsInteger(a[i])));
        Unary<T, T>("Vector128.IsEvenInteger", Vector128.IsEvenInteger, a => Vector128.IsEvenInteger(Opaque(a)), (a, i) => Mask<T>(T.IsEvenInteger(a[i])));
        Unary<T, T>("Vector128.IsOddInteger", Vector128.IsOddInteger, a => Vector128.IsOddInteger(Opaque(a)), (a, i) => Mask<T>(T.IsOddInteger(a[i])));

        Binary<T, T>("Vector128.ConcatLowerLower", Vector128.ConcatLowerLower, (a, b) => Vector128.ConcatLowerLower(Opaque(a), b), (a, b, i) => i < half ? a[i] : b[i - half]);
        Binary<T, T>("Vector128.ConcatLowerUpper", Vector128.ConcatLowerUpper, (a, b) => Vector128.ConcatLowerUpper(Opaque(a), b), (a, b, i) => i < half ? a[i] : b[i]);
        Binary<T, T>("Vector128.ConcatUpperLower", Vector128.ConcatUpperLower, (a, b) => Vector128.ConcatUpperLower(Opaque(a), b), (a, b, i) => i < half ? a[i + half] : b[i - half]);
        Binary<T, T>("Vector128.ConcatUpperUpper", Vector128.ConcatUpperUpper, (a, b) => Vector128.ConcatUpperUpper(Opaque(a), b), (a, b, i) => i < half ? a[i + half] : b[i]);
        Binary<T, T>("Vector128.ZipLower", Vector128.ZipLower, (a, b) => Vector128.ZipLower(Opaque(a), b), (a, b, i) => i % 2 == 0 ? a[i / 2] : b[i / 2]);
        Binary<T, T>("Vector128.ZipUpper", Vector128.ZipUpper, (a, b) => Vector128.ZipUpper(Opaque(a), b), (a, b, i) => i % 2 == 0 ? a[half + i / 2] : b[half + i / 2]);
        Binary<T, T>("Vector128.UnzipEven", Vector128.UnzipEven, (a, b) => Vector128.UnzipEven(Opaque(a), b), (a, b, i) => i < half ? a[2 * i] : b[2 * (i - half)]);
        Binary<T, T>("Vector128.UnzipOdd", Vector128.UnzipOdd, (a, b) => Vector128.UnzipOdd(Opaque(a), b), (a, b, i) => i < half ? a[2 * i + 1] : b[2 * (i - half) + 1]);
        Unary<T, T>("Vector128.Reverse", Vector128.Reverse, a => Vector128.Reverse(Opaque(a)), (a, i) => a[count - 1 - i]);

        CheckVector("Vector128<T>.Indices", Vector128<T>.Indices, i => T.CreateTruncating(i), "");
        for (int seed = 0; seed < 4; seed++)
        {
            T[] a = Inputs<T>(seed);
            T start = a[0], step = a[1];
            string inputs = $"{start}, {step}";
            CheckVector("Vector128.CreateSequence", Vector128.CreateSequence(Opaque(start), Opaque(step)), i => T.CreateTruncating(i) * step + start, inputs);
            CheckVector("Vector128.CreateAlternatingSequence", Vector128.CreateAlternatingSequence(Opaque(start), Opaque(step)), i => i % 2 == 0 ? start : step, inputs);
        }
        T three = T.CreateTruncating(3), two = T.CreateTruncating(2);
        CheckVector("Vector128.CreateSequence(constant)", Vector128.CreateSequence(three, two), i => T.CreateTruncating(i) * two + three, "3, 2");
        CheckVector("Vector128.CreateAlternatingSequence(constant)", Vector128.CreateAlternatingSequence(three, two), i => i % 2 == 0 ? three : two, "3, 2");
        CheckVector("Vector128.CreateGeometricSequence(constant)", Vector128.CreateGeometricSequence(three, two),
                    i => three * T.CreateTruncating(1L << i), "3, 2");

        // Aligned loads and stores.
        T* memory = (T*)NativeMemory.AlignedAlloc(32, 16);
        try
        {
            T[] a = Inputs<T>(7);
            Vector128.StoreAligned(ToVector(a), memory);
            CheckVector("Vector128.LoadAligned", Vector128.LoadAligned(memory), i => a[i], Format(a));
            Vector128.StoreAlignedNonTemporal(Vector128.Reverse(ToVector(a)), memory);
            CheckVector("Vector128.LoadAlignedNonTemporal", Vector128.LoadAlignedNonTemporal(memory), i => a[count - 1 - i], Format(a));
        }
        finally
        {
            NativeMemory.AlignedFree(memory);
        }

        if (IsFloating<T>())
        {
            // These are left as calls to the software implementations (Wasm has no instructions for them).
            if (typeof(T) == typeof(float))
            {
                Ternary<float>("Vector128.FusedMultiplyAdd", Vector128.FusedMultiplyAdd, (a, b, c) => Vector128.FusedMultiplyAdd(Opaque(a), b, c), RFusedMultiplyAdd);
            }
            else
            {
                Ternary<double>("Vector128.FusedMultiplyAdd", Vector128.FusedMultiplyAdd, (a, b, c) => Vector128.FusedMultiplyAdd(Opaque(a), b, c), RFusedMultiplyAdd);
            }
        }
    }
}
