// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Whole-vector equality on ARM64 reduces the difference of the operands with a pairwise maximum, and "MinNative" and
// "MaxNative" are one instruction. What could go wrong: a difference in some element or bit is missed, floating-point
// elements are compared by their bits, or the minimum and maximum are swapped or signed wrongly. String and span
// equality use these comparisons.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

internal static partial class Program
{
    private static void VectorCompares()
    {
        CompareVectors<byte>();
        CompareVectors<short>();
        CompareVectors<int>();
        CompareVectors<long>();
        CompareVectors<ulong>();
        CompareVectors<float>();
        CompareVectors<double>();

        SpecialValues(float.NaN, -0.0f);
        SpecialValues(double.NaN, -0.0);

        CompareStrings();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Equality128<T>(Vector128<T> left, Vector128<T> right) =>
        ((left == right) ? 1 : 0) | ((left != right) ? 2 : 0) |
        (Vector128.EqualsAll(left, right) ? 4 : 0) | (Vector128.EqualsAny(left, right) ? 8 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Equality64<T>(Vector64<T> left, Vector64<T> right) =>
        ((left == right) ? 1 : 0) | ((left != right) ? 2 : 0) |
        (Vector64.EqualsAll(left, right) ? 4 : 0) | (Vector64.EqualsAny(left, right) ? 8 : 0);

    // The results of the four comparisons for vectors which are all equal, all but one element equal, and so on.
    private static int ExpectedEquality(int count, int differences) =>
        ((differences == 0) ? 1 | 4 : 2) | ((differences < count) ? 8 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<T> Minimum128<T>(Vector128<T> left, Vector128<T> right) => Vector128.MinNative(left, right);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<T> Maximum128<T>(Vector128<T> left, Vector128<T> right) => Vector128.MaxNative(left, right);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector64<T> Minimum64<T>(Vector64<T> left, Vector64<T> right) => Vector64.MinNative(left, right);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector64<T> Maximum64<T>(Vector64<T> left, Vector64<T> right) => Vector64.MaxNative(left, right);

    private static void CompareVectors<T>() where T : unmanaged, INumber<T>
    {
        int size = Unsafe.SizeOf<T>();
        int count = Vector128<T>.Count;
        string type = typeof(T).ToString();

        var elements = new T[count];
        var others = new T[count];
        for (int i = 0; i < count; i++)
        {
            elements[i] = T.CreateTruncating(i + 1);
            others[i] = T.CreateTruncating(i + 101);
        }

        Vector128<T> vector = Vector128.Create<T>(elements);
        Vector128<T> other = Vector128.Create<T>(others);
        Vector64<T> lower = vector.GetLower();
        int lowerCount = Vector64<T>.Count;

        Check(Equality128(vector, vector) == ExpectedEquality(count, 0), $"equal Vector128<{type}>");
        Check(Equality128(vector, other) == ExpectedEquality(count, count), $"different Vector128<{type}>");
        Check(Equality64(lower, lower) == ExpectedEquality(lowerCount, 0), $"equal Vector64<{type}>");
        Check(Equality64(lower, other.GetLower()) == ExpectedEquality(lowerCount, lowerCount), $"different Vector64<{type}>");

        for (int position = 0; position < count; position++)
        {
            // The lowest and the highest bit of one element.
            for (int bit = 0; bit < 2; bit++)
            {
                int index = (position * size) + ((bit == 0) ? 0 : size - 1);
                Vector128<byte> bytes = vector.AsByte();
                Vector128<T> changed =
                    bytes.WithElement(index, (byte)(bytes.GetElement(index) ^ ((bit == 0) ? 0x01 : 0x80))).As<byte, T>();

                int result = Equality128(vector, changed);
                Check(result == ExpectedEquality(count, 1),
                      $"Vector128<{type}> with bit {bit} of element {position} changed: {result}");

                if (position < lowerCount)
                {
                    result = Equality64(lower, changed.GetLower());
                    Check(result == ExpectedEquality(lowerCount, 1),
                          $"Vector64<{type}> with bit {bit} of element {position} changed: {result}");
                }
            }

            // All elements but one are different.
            Vector128<T> oneEqual = other.WithElement(position, elements[position]);
            Check(Equality128(vector, oneEqual) == ExpectedEquality(count, count - 1),
                  $"Vector128<{type}> with only element {position} equal");
        }

        CompareMinimum<T>();
    }

    private static void CompareMinimum<T>() where T : unmanaged, INumber<T>
    {
        int count = Vector128<T>.Count;
        var left = new T[count];
        var right = new T[count];

        // Values of both signs and, for unsigned types, with the highest bit set.
        T[] values =
        {
            T.CreateTruncating(1), T.CreateTruncating(-1), T.CreateTruncating(100), T.CreateTruncating(-100),
            T.CreateTruncating(127), T.CreateTruncating(-128), T.CreateTruncating(2)
        };

        for (int shift = 0; shift < values.Length; shift++)
        {
            for (int i = 0; i < count; i++)
            {
                left[i] = values[i % values.Length];
                right[i] = values[(i + shift) % values.Length];
            }

            Vector128<T> a = Vector128.Create<T>(left);
            Vector128<T> b = Vector128.Create<T>(right);
            Vector128<T> minimum = Minimum128(a, b);
            Vector128<T> maximum = Maximum128(a, b);
            Vector64<T> lowerMinimum = Minimum64(a.GetLower(), b.GetLower());
            Vector64<T> lowerMaximum = Maximum64(a.GetLower(), b.GetLower());
            for (int i = 0; i < count; i++)
            {
                T min = T.Min(left[i], right[i]);
                T max = T.Max(left[i], right[i]);
                Check(minimum.GetElement(i) == min, $"MinNative of {left[i]} and {right[i]} as {typeof(T)}");
                Check(maximum.GetElement(i) == max, $"MaxNative of {left[i]} and {right[i]} as {typeof(T)}");
                if (i < Vector64<T>.Count)
                {
                    Check(lowerMinimum.GetElement(i) == min, $"Vector64 MinNative of {left[i]} and {right[i]} as {typeof(T)}");
                    Check(lowerMaximum.GetElement(i) == max, $"Vector64 MaxNative of {left[i]} and {right[i]} as {typeof(T)}");
                }
            }
        }
    }

    // NaN is not equal to itself, and the two zeros are equal.
    private static void SpecialValues<T>(T nan, T negativeZero) where T : unmanaged, INumber<T>
    {
        int count = Vector128<T>.Count;
        int lowerCount = Vector64<T>.Count;
        string type = typeof(T).ToString();
        Vector128<T> ones = Vector128.Create(T.One);

        for (int position = 0; position < count; position++)
        {
            Vector128<T> withNaN = ones.WithElement(position, nan);
            Check(Equality128(withNaN, withNaN) == ExpectedEquality(count, 1), $"NaN in element {position} of {type}");
            if (position < lowerCount)
            {
                Check(Equality64(withNaN.GetLower(), withNaN.GetLower()) == ExpectedEquality(lowerCount, 1),
                      $"NaN in element {position} of Vector64<{type}>");
            }

            Vector128<T> zero = ones.WithElement(position, T.Zero);
            Vector128<T> otherZero = ones.WithElement(position, negativeZero);
            Check(Equality128(zero, otherZero) == ExpectedEquality(count, 0), $"zeros in element {position} of {type}");
            if (position < lowerCount)
            {
                Check(Equality64(zero.GetLower(), otherZero.GetLower()) == ExpectedEquality(lowerCount, 0),
                      $"zeros in element {position} of Vector64<{type}>");
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool StringsEqual(string left, string right) => left == right;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CharsEqual(ReadOnlySpan<char> left, ReadOnlySpan<char> right) => left.SequenceEqual(right);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool BytesEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) => left.SequenceEqual(right);

    private static void CompareStrings()
    {
        for (int length = 0; length <= 40; length++)
        {
            char[] chars = new char[length];
            byte[] bytes = new byte[length];
            for (int i = 0; i < length; i++)
            {
                chars[i] = (char)('a' + (i % 26));
                bytes[i] = (byte)i;
            }

            string text = new string(chars);
            Check(StringsEqual(text, new string(chars)), $"equal strings of length {length}");
            Check(CharsEqual(chars, text), $"equal char spans of length {length}");
            Check(BytesEqual(bytes, (byte[])bytes.Clone()), $"equal byte spans of length {length}");

            for (int position = 0; position < length; position++)
            {
                char[] changedChars = (char[])chars.Clone();
                changedChars[position] ^= '\u8000';
                Check(!StringsEqual(text, new string(changedChars)), $"strings of length {length} differ at {position}");
                Check(!CharsEqual(chars, changedChars), $"char spans of length {length} differ at {position}");

                byte[] changedBytes = (byte[])bytes.Clone();
                changedBytes[position] ^= 0x80;
                Check(!BytesEqual(bytes, changedBytes), $"byte spans of length {length} differ at {position}");
            }
        }
    }
}
