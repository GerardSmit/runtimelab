// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// With AVX2, the methods of Vector<T> and Vector256<T> become one operation on 32 bytes, with a separate implementation
// in the compiler. Compare each with the same operation on the elements, for values at the limits of the type.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

internal static partial class Program
{
    private static void VectorMethods()
    {
        VectorIntegers<byte>();
        VectorIntegers<sbyte>();
        VectorIntegers<short>();
        VectorIntegers<ushort>();
        VectorIntegers<int>();
        VectorIntegers<uint>();
        VectorIntegers<long>();
        VectorIntegers<ulong>();
        VectorIntegers<nint>();
        VectorIntegers<nuint>();
        VectorFloats<float>();
        VectorFloats<double>();
        VectorWidths();
        VectorRounding();
        MultiplyAddEstimates();
        NativeConversions();
        ElementShifts();

        CheckElements(StaticOperator256.Value, i => 11 * (i + 1), "static readonly Vector256, operator");
        CheckElements(StaticMethod256.Value, i => i % 2 == 0 ? 3 : 2 * i, "static readonly Vector256, method");
        CheckElements(StaticOperator.Value, i => 7, "static readonly Vector, operator");
        CheckElements(StaticMethod.Value, i => 4, "static readonly Vector, method");
        if (Sse2.IsSupported)
        {
            CheckElements(StaticSse2.Sum, i => 7, "static readonly Sse2.Add");
            Check(StaticSse2.Mask == 0xFFFF, "static readonly Sse2.MoveMask");
            CheckElements(StaticSse2Zero.Value, i => -1, "static readonly Sse2.CompareEqual");
        }
        if (AdvSimd.IsSupported)
            CheckElements(StaticAdvSimd.Value, i => 7, "static readonly AdvSimd.Add");
        if (Sse42.IsSupported)
            Check(StaticSse42.Value == Crc(0, 5), "static readonly Sse42.Crc32");
        if (ArmBase.IsSupported)
            Check(StaticArmBase.Value == 0xA0000000, "static readonly ArmBase.ReverseElementBits");
    }

    // ILC evaluates simple static constructors itself. It cannot evaluate these operations, but took their results for zero.
    // A class each, because one operation that it refuses leaves the whole constructor to the runtime.
    private static class StaticOperator256
    {
        public static readonly Vector256<int> Value = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8) + Vector256.Create(10, 20, 30, 40, 50, 60, 70, 80);
    }

    private static class StaticMethod256
    {
        public static readonly Vector256<int> Value = Vector256.Max(Vector256.Create(3, 2, 3, 6, 3, 10, 3, 14), Vector256.Create(1, 2, 1, 2, 1, 2, 1, 2));
    }

    private static class StaticOperator
    {
        public static readonly Vector<int> Value = Vector.Create(3) + Vector.Create(4);
    }

    private static class StaticMethod
    {
        public static readonly Vector<int> Value = Vector.Max(Vector.Create(3), Vector.Create(4));
    }

    private static class StaticSse2
    {
        public static readonly Vector128<int> Sum = Sse2.Add(Vector128.Create(3), Vector128.Create(4));
        public static readonly int Mask = Sse2.MoveMask(Vector128<byte>.AllBitsSet);
    }

    // ILC cannot evaluate Vector128.Create for 64-bit targets, but it could evaluate the constructors of the next three classes.
    private static class StaticSse2Zero
    {
        public static readonly Vector128<int> Value = Sse2.CompareEqual(default(Vector128<int>), default(Vector128<int>));
    }

    private static class StaticSse42
    {
        public static readonly uint Value = Sse42.Crc32(0u, 5u);
    }

    private static class StaticArmBase
    {
        public static readonly uint Value = ArmBase.ReverseElementBits(5u);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Crc(uint crc, uint data) => BitOperations.Crc32C(crc, data);

    private static class StaticAdvSimd
    {
        public static readonly Vector128<int> Value = AdvSimd.Add(Vector128.Create(3), Vector128.Create(4));
    }

    private delegate TResult Scalar2<T, TResult>(T left, T right);

    // Bits, because NaN is not equal to itself, and zero is equal to negative zero.
    private static void CheckElements<TVector, T>(TVector vector, Func<int, T> expected, string what)
        where TVector : struct where T : unmanaged
    {
        ReadOnlySpan<T> elements = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<TVector, T>(ref vector), Unsafe.SizeOf<TVector>() / Unsafe.SizeOf<T>());
        for (int i = 0; i < elements.Length; i++)
        {
            T element = expected(i);
            if (!SameBits(elements[i], element))
                Check(false, $"{what} of {typeof(T)}, element {i}: {elements[i]} instead of {element}");
        }
    }

    private static bool SameBits<T>(T left, T right) where T : unmanaged =>
        MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in left)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in right)));

    private static T LaneMask<T>(bool value) where T : unmanaged
    {
        T mask = default;
        MemoryMarshal.AsBytes(new Span<T>(ref mask)).Fill((byte)(value ? 0xFF : 0));
        return mask;
    }

    // Repeats the values from a start index, with a step so that all pairs of values meet.
    private static T[] Lanes<T>(ReadOnlySpan<T> values, int start, int step)
    {
        var lanes = new T[64];
        for (int i = 0; i < lanes.Length; i++)
            lanes[i] = values[(start + i * step) % values.Length];
        return lanes;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Compares<T>(T[] a, T[] b) where T : unmanaged, INumber<T>
    {
        var x = new Vector<T>(a);
        var y = new Vector<T>(b);
        CheckElements(Vector.Equals(x, y), i => LaneMask<T>(a[i] == b[i]), "Equals");
        CheckElements(Vector.GreaterThan(x, y), i => LaneMask<T>(a[i] > b[i]), "GreaterThan");
        CheckElements(Vector.GreaterThanOrEqual(x, y), i => LaneMask<T>(a[i] >= b[i]), "GreaterThanOrEqual");
        CheckElements(Vector.LessThan(x, y), i => LaneMask<T>(a[i] < b[i]), "LessThan");
        CheckElements(Vector.LessThanOrEqual(x, y), i => LaneMask<T>(a[i] <= b[i]), "LessThanOrEqual");
        CheckWhole(Vector<T>.Count, a, b, (l, r) => l == r, Vector.EqualsAll(x, y), Vector.EqualsAny(x, y), "Equals");
        CheckWhole(Vector<T>.Count, a, b, (l, r) => l == r, x == y, Vector.EqualsAny(x, y), "==");
        Check((x != y) == !(x == y), $"!= of {typeof(T)}");
        CheckWhole(Vector<T>.Count, a, b, (l, r) => l > r, Vector.GreaterThanAll(x, y), Vector.GreaterThanAny(x, y), "GreaterThan");
        CheckWhole(Vector<T>.Count, a, b, (l, r) => l >= r, Vector.GreaterThanOrEqualAll(x, y), Vector.GreaterThanOrEqualAny(x, y), "GreaterThanOrEqual");
        CheckWhole(Vector<T>.Count, a, b, (l, r) => l < r, Vector.LessThanAll(x, y), Vector.LessThanAny(x, y), "LessThan");
        CheckWhole(Vector<T>.Count, a, b, (l, r) => l <= r, Vector.LessThanOrEqualAll(x, y), Vector.LessThanOrEqualAny(x, y), "LessThanOrEqual");
        CheckElements(Vector.Max(x, y), i => T.Max(a[i], b[i]), "Max");
        CheckElements(Vector.Min(x, y), i => T.Min(a[i], b[i]), "Min");
        // The processor decides what these return for NaN, and for zeros of different signs. On x86 it is the second operand.
        bool ordered = true;
        for (int i = 0; i < a.Length && !Sse2.IsSupported; i++)
            ordered &= a[i] < b[i] || a[i] > b[i] || SameBits(a[i], b[i]);
        if (ordered)
        {
            CheckElements(Vector.MaxNative(x, y), i => a[i] > b[i] ? a[i] : b[i], "MaxNative");
            CheckElements(Vector.MinNative(x, y), i => a[i] < b[i] ? a[i] : b[i], "MinNative");
            CheckElements(Vector128.MaxNative(Vector128.Create(a), Vector128.Create(b)), i => a[i] > b[i] ? a[i] : b[i], "Vector128.MaxNative");
            CheckElements(Vector128.MinNative(Vector128.Create(a), Vector128.Create(b)), i => a[i] < b[i] ? a[i] : b[i], "Vector128.MinNative");
            CheckElements(Vector256.MaxNative(Vector256.Create(a), Vector256.Create(b)), i => a[i] > b[i] ? a[i] : b[i], "Vector256.MaxNative");
        }

        Vector256<T> v = Vector256.Create(a);
        Vector256<T> w = Vector256.Create(b);
        CheckElements(Vector256.Equals(v, w), i => LaneMask<T>(a[i] == b[i]), "Vector256.Equals");
        CheckElements(Vector256.GreaterThan(v, w), i => LaneMask<T>(a[i] > b[i]), "Vector256.GreaterThan");
        CheckElements(Vector256.GreaterThanOrEqual(v, w), i => LaneMask<T>(a[i] >= b[i]), "Vector256.GreaterThanOrEqual");
        CheckElements(Vector256.LessThan(v, w), i => LaneMask<T>(a[i] < b[i]), "Vector256.LessThan");
        CheckElements(Vector256.LessThanOrEqual(v, w), i => LaneMask<T>(a[i] <= b[i]), "Vector256.LessThanOrEqual");
        CheckWhole(Vector256<T>.Count, a, b, (l, r) => l == r, v == w, Vector256.EqualsAny(v, w), "Vector256.Equals");
        CheckWhole(Vector256<T>.Count, a, b, (l, r) => l > r, Vector256.GreaterThanAll(v, w), Vector256.GreaterThanAny(v, w), "Vector256.GreaterThan");
        CheckWhole(Vector256<T>.Count, a, b, (l, r) => l <= r, Vector256.LessThanOrEqualAll(v, w), Vector256.LessThanOrEqualAny(v, w), "Vector256.LessThanOrEqual");
        CheckElements(Vector256.Max(v, w), i => T.Max(a[i], b[i]), "Vector256.Max");
        CheckElements(Vector256.Min(v, w), i => T.Min(a[i], b[i]), "Vector256.Min");
        CheckElements(Vector256.Create(b[3]), i => b[3], "Vector256.Create");

        uint bits = 0;
        for (int i = 0; i < Vector256<T>.Count; i++)
            bits |= T.IsNegative(a[i]) || (T.Zero - T.One > T.Zero && a[i] > (T.Zero - T.One) / (T.One + T.One)) ? 1u << i : 0;
        Check(v.ExtractMostSignificantBits() == bits, $"ExtractMostSignificantBits of {typeof(T)}");

        int first = -1;
        for (int i = Vector<T>.Count - 1; i >= 0; i--)
            first = a[i] == b[5] ? i : first;
        Check(Vector.IndexOf(x, b[5]) == first, $"IndexOf of {typeof(T)}");
    }

    private static void CheckWhole<T>(int count, T[] a, T[] b, Scalar2<T, bool> compare, bool all, bool any, string what)
    {
        bool expectedAll = true;
        bool expectedAny = false;
        for (int i = 0; i < count; i++)
        {
            expectedAll &= compare(a[i], b[i]);
            expectedAny |= compare(a[i], b[i]);
        }
        Check(all == expectedAll, $"{what} of all {typeof(T)}");
        Check(any == expectedAny, $"{what} of any {typeof(T)}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void IntegerMath<T>(T[] a, T[] b, int shift) where T : unmanaged, IBinaryInteger<T>
    {
        var x = new Vector<T>(a);
        var y = new Vector<T>(b);
        int size = Unsafe.SizeOf<T>() * 8;
        CheckElements(Vector.Abs(x), i => unchecked(a[i] < T.Zero ? T.Zero - a[i] : a[i]), "Abs");
        CheckElements(-x, i => unchecked(T.Zero - a[i]), "negation");
        CheckElements(~x, i => ~a[i], "complement");
        CheckElements(x * b[1], i => unchecked(a[i] * b[1]), "multiplication by an element");
        CheckElements(x << shift, i => a[i] << (shift & (size - 1)), $"<< {shift}");
        CheckElements(x >> shift, i => a[i] >> (shift & (size - 1)), $">> {shift}");
        CheckElements(x >>> shift, i => a[i] >>> (shift & (size - 1)), $">>> {shift}");
        CheckElements(Vector.AndNot(x, y), i => a[i] & ~b[i], "AndNot");
        CheckElements(Vector.ConditionalSelect(x, y, new Vector<T>(b[2])), i => (b[i] & a[i]) | (b[2] & ~a[i]), "ConditionalSelect");

        Vector256<T> v = Vector256.Create(a);
        CheckElements(Vector256.Abs(v), i => unchecked(a[i] < T.Zero ? T.Zero - a[i] : a[i]), "Vector256.Abs");
        CheckElements(~v, i => ~a[i], "Vector256 complement");
        CheckElements(v << shift, i => a[i] << (shift & (size - 1)), $"Vector256 << {shift}");
        CheckElements(v >> shift, i => a[i] >> (shift & (size - 1)), $"Vector256 >> {shift}");
        CheckElements(v >>> shift, i => a[i] >>> (shift & (size - 1)), $"Vector256 >>> {shift}");

        T sum = T.Zero;
        for (int i = 0; i < Vector256<T>.Count; i++)
            sum = unchecked(sum + a[i]);
        Check(Vector256.Sum(v) == sum, $"Vector256.Sum of {typeof(T)}");
    }

    private static void VectorIntegers<T>() where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        T two = T.One + T.One;
        ReadOnlySpan<T> values = [T.Zero, T.One, T.MaxValue, T.MinValue, T.MaxValue - T.One, T.MinValue + T.One, two,
            T.MaxValue / two, T.MaxValue / two + T.One, unchecked(T.Zero - T.One), T.CreateTruncating(85)];
        for (int step = 0; step < values.Length; step++)
        {
            T[] a = Lanes(values, 0, 1);
            T[] b = Lanes(values, step, step % 3);
            Compares(a, b);
            Compares(a, Lanes(values, step, 1));
            IntegerMath(a, b, step * 7 - 9);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FloatMath<T>(T[] a, T[] b) where T : unmanaged, IBinaryFloatingPointIeee754<T>
    {
        var x = new Vector<T>(a);
        Vector256<T> v = Vector256.Create(a);
        CheckElements(Vector.Abs(x), i => T.Abs(a[i]), "Abs");
        CheckElements(-x, i => -a[i], "negation");
        CheckElements(Vector256.Abs(v), i => T.Abs(a[i]), "Vector256.Abs");

        // The sign of a NaN result is not specified.
        CheckElements(Vector.ConditionalSelect(Vector.Equals(x, x), x / b[1], Vector<T>.Zero), i => T.IsNaN(a[i]) ? T.Zero : a[i] / b[1], "division by an element");
        CheckElements(Vector.SquareRoot(Vector.Abs(x)), i => T.Sqrt(T.Abs(a[i])), "SquareRoot");
        CheckElements(Vector256.Sqrt(Vector256.Abs(v)), i => T.Sqrt(T.Abs(a[i])), "Vector256.Sqrt");
    }

    private static void VectorFloats<T>() where T : unmanaged, IBinaryFloatingPointIeee754<T>, IMinMaxValue<T>
    {
        ReadOnlySpan<T> values = [T.Zero, T.One, T.NegativeZero, T.NaN, T.PositiveInfinity, T.NegativeInfinity, T.MaxValue, T.MinValue,
            T.Epsilon, T.NegativeOne, T.CreateChecked(0.1)];
        for (int step = 0; step < values.Length; step++)
        {
            T[] a = Lanes(values, 0, 1);
            Compares(a, Lanes(values, step, 1));
            Compares(a, Lanes(values, step, 0));
            FloatMath(a, Lanes<T>([T.One, T.CreateChecked(3)], 0, 1));
        }
        T[] plain = Lanes<T>([T.One, T.CreateChecked(3)], 0, 1);
        Compares(plain, plain);
        Compares(plain, Lanes<T>([T.MaxValue, T.NegativeOne, T.Epsilon], 0, 1));

        // Large and small values, where the order of the additions decides the result.
        var terms = new T[64];
        for (int i = 0; i < terms.Length; i++)
            terms[i] = T.CreateChecked((i % 3 == 0 ? 1e20 : i % 3 == 1 ? -1e20 : 1.1) * (i + 1));
        T Sum(int start, int count) => count == 1 ? terms[start] : Sum(start, count / 2) + Sum(start + count / 2, count / 2);
        Check(Vector256.Sum(Vector256.Create(terms)) == Sum(0, Vector256<T>.Count), $"Vector256.Sum of {typeof(T)}");
        if (Vector256.IsHardwareAccelerated && Vector<T>.Count == Vector256<T>.Count)
            Check(Vector.Sum(new Vector<T>(terms)) == Sum(0, Vector<T>.Count), $"Sum of {typeof(T)}");
    }

    private static void VectorWidths()
    {
        for (int start = 0; start < 8; start++)
        {
            byte[] bytes = Lanes<byte>([0, 1, 127, 128, 255, 200, 7], start, 1);
            sbyte[] sbytes = Lanes<sbyte>([0, 1, 127, -128, -1, -100, 7], start, 1);
            short[] shorts = Lanes<short>([0, 1, 127, 128, -128, -129, short.MaxValue, short.MinValue, -1], start, 1);
            ushort[] ushorts = Lanes<ushort>([0, 1, 255, 256, ushort.MaxValue, 32768], start, 1);
            int[] ints = Lanes<int>([0, 1, 32767, 32768, -32768, -32769, int.MaxValue, int.MinValue, -1, 16777217], start, 1);
            uint[] uints = Lanes<uint>([0u, 1, 65535, 65536, uint.MaxValue, 0x80000000, 0x80000080, 0x80000081, 16777217], start, 1);
            long[] longs = Lanes<long>([0L, 1, int.MaxValue, int.MaxValue + 1L, int.MinValue, int.MinValue - 1L, long.MaxValue, long.MinValue, -1], start, 1);
            ulong[] ulongs = Lanes<ulong>([0ul, 1, uint.MaxValue, uint.MaxValue + 1ul, ulong.MaxValue, 1ul << 63], start, 1);
            float[] floats = Lanes<float>([0f, 1.5f, -0f, float.PositiveInfinity, 1e-40f, float.MaxValue, -2.5f], start, 1);
            double[] doubles = Lanes<double>([0.0, 1.5, -0.0, double.NegativeInfinity, 1e300, 0.1, 1e-42, 16777217.0], start, 1);

            CheckElements(Vector.WidenLower(new Vector<byte>(bytes)), i => (ushort)bytes[i], "WidenLower");
            CheckElements(Vector.WidenUpper(new Vector<byte>(bytes)), i => (ushort)bytes[i + Vector<ushort>.Count], "WidenUpper");
            CheckElements(Vector.WidenLower(new Vector<sbyte>(sbytes)), i => (short)sbytes[i], "WidenLower");
            CheckElements(Vector.WidenUpper(new Vector<sbyte>(sbytes)), i => (short)sbytes[i + Vector<short>.Count], "WidenUpper");
            CheckElements(Vector.WidenLower(new Vector<short>(shorts)), i => (int)shorts[i], "WidenLower");
            CheckElements(Vector.WidenUpper(new Vector<ushort>(ushorts)), i => (uint)ushorts[i + Vector<uint>.Count], "WidenUpper");
            CheckElements(Vector.WidenLower(new Vector<int>(ints)), i => (long)ints[i], "WidenLower");
            CheckElements(Vector.WidenUpper(new Vector<uint>(uints)), i => (ulong)uints[i + Vector<ulong>.Count], "WidenUpper");
            CheckElements(Vector.WidenLower(new Vector<float>(floats)), i => (double)floats[i], "WidenLower");
            CheckElements(Vector.WidenUpper(new Vector<float>(floats)), i => (double)floats[i + Vector<double>.Count], "WidenUpper");
            CheckElements(Vector256.WidenUpper(Vector256.Create(sbytes)), i => (short)sbytes[i + 16], "Vector256.WidenUpper");

            T Element<T>(T[] values, int i, int count) => i < count ? values[i] : values[63 - (i - count)];
            Vector<T> High<T>(T[] values)
            {
                var high = new T[Vector<T>.Count];
                for (int i = 0; i < high.Length; i++)
                    high[i] = values[63 - i];
                return new Vector<T>(high);
            }
            CheckElements(Vector.Narrow(new Vector<short>(shorts), High(shorts)), i => unchecked((sbyte)Element(shorts, i, Vector<short>.Count)), "Narrow");
            CheckElements(Vector.Narrow(new Vector<ushort>(ushorts), High(ushorts)), i => unchecked((byte)Element(ushorts, i, Vector<short>.Count)), "Narrow");
            CheckElements(Vector.Narrow(new Vector<int>(ints), High(ints)), i => unchecked((short)Element(ints, i, Vector<int>.Count)), "Narrow");
            CheckElements(Vector.Narrow(new Vector<long>(longs), High(longs)), i => unchecked((int)Element(longs, i, Vector<long>.Count)), "Narrow");
            CheckElements(Vector.Narrow(new Vector<double>(doubles), High(doubles)), i => (float)Element(doubles, i, Vector<double>.Count), "Narrow");
            CheckElements(Vector.NarrowWithSaturation(new Vector<short>(shorts), High(shorts)), i => sbyte.CreateSaturating(Element(shorts, i, Vector<short>.Count)), "NarrowWithSaturation");
            CheckElements(Vector.NarrowWithSaturation(new Vector<ushort>(ushorts), High(ushorts)), i => byte.CreateSaturating(Element(ushorts, i, Vector<short>.Count)), "NarrowWithSaturation");
            CheckElements(Vector.NarrowWithSaturation(new Vector<int>(ints), High(ints)), i => short.CreateSaturating(Element(ints, i, Vector<int>.Count)), "NarrowWithSaturation");
            CheckElements(Vector.NarrowWithSaturation(new Vector<uint>(uints), High(uints)), i => ushort.CreateSaturating(Element(uints, i, Vector<int>.Count)), "NarrowWithSaturation");
            CheckElements(Vector.NarrowWithSaturation(new Vector<long>(longs), High(longs)), i => int.CreateSaturating(Element(longs, i, Vector<long>.Count)), "NarrowWithSaturation");
            CheckElements(Vector.NarrowWithSaturation(new Vector<ulong>(ulongs), High(ulongs)), i => uint.CreateSaturating(Element(ulongs, i, Vector<long>.Count)), "NarrowWithSaturation");

            CheckElements(Vector.ConvertToSingle(new Vector<int>(ints)), i => (float)ints[i], "ConvertToSingle");
            CheckElements(Vector.ConvertToSingle(new Vector<uint>(uints)), i => (float)uints[i], "ConvertToSingle");
            float[] limits = Lanes<float>([0.9f, -0.9f, 2147483648f, 2147483520f, -2147483648f, -2147483904f, 4294967296f, 4294967040f,
                float.NaN, float.PositiveInfinity, float.NegativeInfinity, 1e30f, -1.5f, 3000000000f], start, 1);
            CheckElements(Vector.ConvertToInt32(new Vector<float>(limits)), i => int.CreateSaturating(limits[i]), "ConvertToInt32");
            CheckElements(Vector.ConvertToUInt32(new Vector<float>(limits)), i => uint.CreateSaturating(limits[i]), "ConvertToUInt32");
            CheckElements(Vector256.ConvertToInt32(Vector256.Create(limits)), i => int.CreateSaturating(limits[i]), "Vector256.ConvertToInt32");
            CheckElements(Vector256.ConvertToUInt32(Vector256.Create(limits)), i => uint.CreateSaturating(limits[i]), "Vector256.ConvertToUInt32");
        }
    }

    private static void VectorRounding()
    {
        for (int start = 0; start < 8; start++)
        {
            float[] floats = Lanes<float>([0.5f, 1.5f, 2.5f, -0.5f, -1.5f, -0f, 8388609f, 1e30f, float.NegativeInfinity, 0.49999997f, -2.7f], start, 1);
            double[] doubles = Array.ConvertAll(floats, x => (double)x);
            var x = new Vector<float>(floats);
            var y = new Vector<double>(doubles);
            CheckElements(Vector.Floor(x), i => MathF.Floor(floats[i]), "Floor");
            CheckElements(Vector.Ceiling(x), i => MathF.Ceiling(floats[i]), "Ceiling");
            CheckElements(Vector.Truncate(x), i => MathF.Truncate(floats[i]), "Truncate");
            CheckElements(Vector.Round(x), i => MathF.Round(floats[i]), "Round");
            CheckElements(Vector.Round(x, MidpointRounding.AwayFromZero), i => MathF.Round(floats[i], MidpointRounding.AwayFromZero), "Round away from zero");
            CheckElements(Vector.Floor(y), i => Math.Floor(doubles[i]), "Floor");
            CheckElements(Vector.Ceiling(y), i => Math.Ceiling(doubles[i]), "Ceiling");
            CheckElements(Vector.Truncate(y), i => Math.Truncate(doubles[i]), "Truncate");
            CheckElements(Vector.Round(y), i => Math.Round(doubles[i]), "Round");
            CheckElements(Vector256.Round(Vector256.Create(floats)), i => MathF.Round(floats[i]), "Vector256.Round");

            // The product alone is not exact.
            var a = new Vector<float>(1.0000001f);
            CheckElements(Vector.FusedMultiplyAdd(a, a, new Vector<float>(-1f)), i => MathF.FusedMultiplyAdd(1.0000001f, 1.0000001f, -1f), "FusedMultiplyAdd");
            var b = new Vector<double>(1.0000000000000002);
            CheckElements(Vector.FusedMultiplyAdd(b, b, new Vector<double>(-1)), i => Math.FusedMultiplyAdd(1.0000000000000002, 1.0000000000000002, -1), "FusedMultiplyAdd");
        }
    }

    // With AVX2 it rounds once, and without it twice. Both are allowed, but all sizes have to do the same.
    private static void MultiplyAddEstimates()
    {
        // The product is 1 when it is rounded, so that the sum is zero.
        float f = Opaque(1f / (1 << 20)), fx = 1 + f, fy = 1 - f;
        double d = Opaque(1.0 / (1L << 40)), dx = 1 + d, dy = 1 - d;
        float single = float.MultiplyAddEstimate(fx, fy, -1);
        double real = double.MultiplyAddEstimate(dx, dy, -1);
        bool fused = Vector256.IsHardwareAccelerated;
        Check(single == (fused ? -(f * f) : 0), "float.MultiplyAddEstimate");
        Check(real == (fused ? -(d * d) : 0), "double.MultiplyAddEstimate");
        Check(float.MultiplyAddEstimate(1 + 1f / (1 << 20), 1 - 1f / (1 << 20), -1) == single, "float.MultiplyAddEstimate of constants");
        Check(double.MultiplyAddEstimate(1 + 1.0 / (1L << 40), 1 - 1.0 / (1L << 40), -1) == real, "double.MultiplyAddEstimate of constants");

        CheckElements(Vector2.MultiplyAddEstimate(new Vector2(fx), new Vector2(fy), new Vector2(-1)), i => single, "Vector2.MultiplyAddEstimate");
        CheckElements(Vector3.MultiplyAddEstimate(new Vector3(fx), new Vector3(fy), new Vector3(-1)), i => single, "Vector3.MultiplyAddEstimate");
        CheckElements(Vector4.MultiplyAddEstimate(new Vector4(fx), new Vector4(fy), new Vector4(-1)), i => single, "Vector4.MultiplyAddEstimate");
        CheckElements(Vector64.MultiplyAddEstimate(Vector64.Create(fx), Vector64.Create(fy), Vector64.Create(-1f)), i => single, "Vector64.MultiplyAddEstimate");
        CheckElements(Vector64.MultiplyAddEstimate(Vector64.Create(dx), Vector64.Create(dy), Vector64.Create(-1.0)), i => real, "Vector64.MultiplyAddEstimate");
        CheckElements(Vector128.MultiplyAddEstimate(Vector128.Create(fx), Vector128.Create(fy), Vector128.Create(-1f)), i => single, "Vector128.MultiplyAddEstimate");
        CheckElements(Vector128.MultiplyAddEstimate(Vector128.Create(dx), Vector128.Create(dy), Vector128.Create(-1.0)), i => real, "Vector128.MultiplyAddEstimate");
        CheckElements(Vector256.MultiplyAddEstimate(Vector256.Create(fx), Vector256.Create(fy), Vector256.Create(-1f)), i => single, "Vector256.MultiplyAddEstimate");
        CheckElements(Vector256.MultiplyAddEstimate(Vector256.Create(dx), Vector256.Create(dy), Vector256.Create(-1.0)), i => real, "Vector256.MultiplyAddEstimate");
        CheckElements(Vector512.MultiplyAddEstimate(Vector512.Create(fx), Vector512.Create(fy), Vector512.Create(-1f)), i => single, "Vector512.MultiplyAddEstimate");
        CheckElements(Vector512.MultiplyAddEstimate(Vector512.Create(dx), Vector512.Create(dy), Vector512.Create(-1.0)), i => real, "Vector512.MultiplyAddEstimate");
        CheckElements(Vector.MultiplyAddEstimate(new Vector<float>(fx), new Vector<float>(fy), new Vector<float>(-1)), i => single, "Vector.MultiplyAddEstimate");
        CheckElements(Vector.MultiplyAddEstimate(new Vector<double>(dx), new Vector<double>(dy), new Vector<double>(-1)), i => real, "Vector.MultiplyAddEstimate");

        // The order of the operands.
        Check(float.MultiplyAddEstimate(Opaque(2f), Opaque(3f), Opaque(5f)) == 11, "float.MultiplyAddEstimate, operands");
        CheckElements(Vector128.MultiplyAddEstimate(Vector128.Create(Opaque(2.0)), Vector128.Create(Opaque(3.0)), Vector128.Create(Opaque(5.0))), i => 11.0, "Vector128.MultiplyAddEstimate, operands");
    }

    // The results for NaN and for values out of range depend on the processor.
    private static void NativeConversions()
    {
        for (int start = 0; start < 8; start++)
        {
            float[] floats = Lanes<float>([0.9f, -0.9f, 2147483520f, -2147483648f, 1.5f, -1.5f, -0f, 16777217f], start, 1);
            CheckElements(Vector128.ConvertToInt32Native(Vector128.Create(floats)), i => (int)floats[i], "Vector128.ConvertToInt32Native");
            CheckElements(Vector256.ConvertToInt32Native(Vector256.Create(floats)), i => (int)floats[i], "Vector256.ConvertToInt32Native");
            CheckElements(Vector512.ConvertToInt32Native(Vector512.Create(floats)), i => (int)floats[i], "Vector512.ConvertToInt32Native");
            CheckElements(Vector.ConvertToInt32Native(new Vector<float>(floats)), i => (int)floats[i], "Vector.ConvertToInt32Native");

            float[] x = Lanes<float>([1.0000001f, 3f, -0f, float.NaN, 1e30f], start, 1);
            float[] y = Lanes<float>([1.0000001f, 0.33333334f, 5f, 1e30f], start, 1);
            float[] z = Lanes<float>([-1f, 0f, float.NegativeInfinity], start, 1);
            CheckElements(Vector128.FusedMultiplyAdd(Vector128.Create(x), Vector128.Create(y), Vector128.Create(z)),
                i => MathF.FusedMultiplyAdd(x[i], y[i], z[i]), "Vector128.FusedMultiplyAdd");
            double[] dx = Array.ConvertAll(x, v => (double)v / 3), dy = Array.ConvertAll(y, v => (double)v / 7), dz = Array.ConvertAll(z, v => (double)v);
            CheckElements(Vector128.FusedMultiplyAdd(Vector128.Create(dx), Vector128.Create(dy), Vector128.Create(dz)),
                i => Math.FusedMultiplyAdd(dx[i], dy[i], dz[i]), "Vector128.FusedMultiplyAdd");
        }
    }

    // These shift each element by its own count, which comes from the exponent and can be negative or too large.
    private static void ElementShifts()
    {
        for (int start = 0; start < 16; start++)
        {
            float[] floats = Lanes<float>([0f, 1f, -1f, 2f, 3f, 0.5f, 1.5f, 8388607f, 8388608f, 8388609f, 16777215f, 16777216f, 1e30f,
                float.Epsilon, float.NaN, float.NegativeInfinity, -5f], start, 1);
            double[] doubles = Lanes<double>([0, 1, -1, 2, 3, 0.5, 4503599627370495, 4503599627370497, 9007199254740991, 9007199254740992, 1e300,
                double.Epsilon, double.NaN, double.PositiveInfinity, -7], start, 1);
            CheckElements(Vector128.IsOddInteger(Vector128.Create(floats)), i => LaneMask<float>(float.IsOddInteger(floats[i])), "Vector128.IsOddInteger");
            CheckElements(Vector128.IsEvenInteger(Vector128.Create(floats)), i => LaneMask<float>(float.IsEvenInteger(floats[i])), "Vector128.IsEvenInteger");
            CheckElements(Vector128.IsOddInteger(Vector128.Create(doubles)), i => LaneMask<double>(double.IsOddInteger(doubles[i])), "Vector128.IsOddInteger");
            CheckElements(Vector128.IsEvenInteger(Vector128.Create(doubles)), i => LaneMask<double>(double.IsEvenInteger(doubles[i])), "Vector128.IsEvenInteger");
            CheckElements(Vector256.IsOddInteger(Vector256.Create(floats)), i => LaneMask<float>(float.IsOddInteger(floats[i])), "Vector256.IsOddInteger");
            CheckElements(Vector256.IsEvenInteger(Vector256.Create(doubles)), i => LaneMask<double>(double.IsEvenInteger(doubles[i])), "Vector256.IsEvenInteger");
            CheckElements(Vector512.IsOddInteger(Vector512.Create(floats)), i => LaneMask<float>(float.IsOddInteger(floats[i])), "Vector512.IsOddInteger");
            CheckElements(Vector.IsOddInteger(new Vector<double>(doubles)), i => LaneMask<double>(double.IsOddInteger(doubles[i])), "Vector.IsOddInteger");
        }
    }
}
