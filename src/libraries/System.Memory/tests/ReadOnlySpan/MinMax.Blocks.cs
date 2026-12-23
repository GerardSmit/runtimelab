// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Xunit;

namespace System.SpanTests
{
    public static partial class ReadOnlySpanTests
    {
        // The vectorized paths work on blocks of four 128-bit vectors: 64 elements of one byte, 32 of two bytes, 16 of four
        // bytes and 8 of eight bytes. The lengths cover less than a block, exactly one, one and a rest, and two.
        [Fact]
        public static void MinMaxBlocks_Byte_ExtremeAtEveryPosition() =>
            MinMaxBlocksIntegers<byte>(Enumerable.Range(1, 145));

        [Fact]
        public static void MinMaxBlocks_SByte_ExtremeAtEveryPosition() =>
            MinMaxBlocksIntegers<sbyte>(Enumerable.Range(1, 70).Concat(new[] { 79, 80, 81, 95, 96, 111, 112, 127, 128, 143, 144, 145 }));

        [Fact]
        public static void MinMaxBlocks_TwoByteTypes_ExtremeAtEveryPosition()
        {
            MinMaxBlocksIntegers<short>(Enumerable.Range(1, 80));
            MinMaxBlocksIntegers<ushort>(Enumerable.Range(1, 80));
            MinMaxBlocksIntegers<char>(Enumerable.Range(1, 80));
        }

        [Fact]
        public static void MinMaxBlocks_LargerIntegerTypes_ExtremeAtEveryPosition()
        {
            MinMaxBlocksIntegers<int>(Enumerable.Range(1, 45));
            MinMaxBlocksIntegers<uint>(Enumerable.Range(1, 45));
            MinMaxBlocksIntegers<long>(Enumerable.Range(1, 45));
            MinMaxBlocksIntegers<ulong>(Enumerable.Range(1, 45));
            MinMaxBlocksIntegers<nint>(Enumerable.Range(1, 45));
            MinMaxBlocksIntegers<nuint>(Enumerable.Range(1, 45));
        }

        [Fact]
        public static void MinMaxBlocks_UnsignedTopBit_IsLarger()
        {
            MinMaxBlocksTopBit<byte>(0x80);
            MinMaxBlocksTopBit<ushort>(0x8000);
            MinMaxBlocksTopBit<char>((char)0x8000);
            MinMaxBlocksTopBit<uint>(0x8000_0000);
            MinMaxBlocksTopBit<ulong>(0x8000_0000_0000_0000);
        }

        [Fact]
        public static void MinMaxBlocks_NotVectorizedTypes_ExtremeAtEveryPosition()
        {
            MinMaxBlocksExtremes<Half>(new[] { 40 }, static random => (Half)random.Next(-1000, 1001));
            MinMaxBlocksExtremes<decimal>(new[] { 40 }, static random => random.Next(-1000, 1001));
        }

        [Fact]
        public static void MinMaxBlocks_Float_MatchesScalarOrder() =>
            MinMaxBlocksFloatingPoint<float>(static payload => BitConverter.Int32BitsToSingle(0x7FC00000 | payload), float.Epsilon);

        [Fact]
        public static void MinMaxBlocks_Double_MatchesScalarOrder() =>
            MinMaxBlocksFloatingPoint<double>(static payload => BitConverter.Int64BitsToDouble(0x7FF8000000000000 | (long)payload), double.Epsilon);

        [Fact]
        public static void MinMaxBlocks_Slice_IgnoresElementsOutsideTheSpan()
        {
            MinMaxBlocksSlices<byte>(byte.MinValue, byte.MaxValue, 145);
            MinMaxBlocksSlices<sbyte>(sbyte.MinValue, sbyte.MaxValue, 145);
            MinMaxBlocksSlices<short>(short.MinValue, short.MaxValue, 75);
            MinMaxBlocksSlices<int>(int.MinValue, int.MaxValue, 40);
            MinMaxBlocksSlices<long>(long.MinValue, long.MaxValue, 40);
            MinMaxBlocksSlices<float>(float.NaN, float.PositiveInfinity, 40);
            MinMaxBlocksSlices<double>(double.NaN, double.PositiveInfinity, 40);
        }

        [Fact]
        public static void MinMaxBlocks_Comparers_LongInputs()
        {
            MinMaxBlocksComparers<byte>(200);
            MinMaxBlocksComparers<ushort>(200);
            MinMaxBlocksComparers<int>(200);
            MinMaxBlocksComparers<ulong>(200);
            MinMaxBlocksComparers<float>(200);
            MinMaxBlocksComparers<double>(200);
        }

        private static void MinMaxBlocksIntegers<T>(IEnumerable<int> lengths)
            where T : unmanaged, INumber<T>, IMinMaxValue<T> =>
            MinMaxBlocksExtremes<T>(lengths, static random =>
            {
                T value = T.CreateTruncating(random.NextInt64(long.MinValue, long.MaxValue));

                // MinValue and MaxValue are kept for the element that has to be found.
                return value == T.MinValue || value == T.MaxValue ? T.One : value;
            });

        private static void MinMaxBlocksExtremes<T>(IEnumerable<int> lengths, Func<Random, T> next)
            where T : unmanaged, INumber<T>, IMinMaxValue<T>
        {
            Random random = new Random(42);
            foreach (int length in lengths)
            {
                T[] values = new T[length];
                for (int i = 0; i < length; i++)
                {
                    values[i] = next(random);
                }

                MinMaxBlocksCheck<T>(values, -1);

                // All other elements are strictly between MinValue and MaxValue, so the planted one is the expected result.
                for (int position = 0; position < length; position++)
                {
                    T original = values[position];

                    values[position] = T.MinValue;
                    MinMaxBlocksAssert(T.MinValue, ((ReadOnlySpan<T>)values).Min(), "Min", length, position);

                    values[position] = T.MaxValue;
                    MinMaxBlocksAssert(T.MaxValue, ((ReadOnlySpan<T>)values).Max(), "Max", length, position);

                    values[position] = original;
                }
            }
        }

        private static void MinMaxBlocksTopBit<T>(T topBit)
            where T : unmanaged, INumber<T>
        {
            T[] values = new T[150];
            for (int position = 0; position < values.Length; position++)
            {
                values.AsSpan().Fill(topBit - T.One);
                values[position] = topBit;
                MinMaxBlocksCheck<T>(values, position);

                values.AsSpan().Fill(topBit);
                values[position] = topBit - T.One;
                MinMaxBlocksCheck<T>(values, position);
            }
        }

        private static void MinMaxBlocksFloatingPoint<T>(Func<int, T> nan, T epsilon)
            where T : unmanaged, IFloatingPointIeee754<T>, IMinMaxValue<T>
        {
            Random random = new Random(42);

            for (int length = 1; length <= 40; length++)
            {
                T[] values = new T[length];
                for (int i = 0; i < length; i++)
                {
                    values[i] = T.CreateTruncating(random.Next(-1000, 1001));
                }

                MinMaxBlocksCheck<T>(values, -1);

                for (int position = 0; position < length; position++)
                {
                    T original = values[position];
                    foreach (T special in new[] { T.MinValue, T.MaxValue, T.NegativeInfinity, T.PositiveInfinity, nan(position + 1) })
                    {
                        values[position] = special;
                        MinMaxBlocksCheck<T>(values, position);
                    }

                    values[position] = original;
                }

                // Only NaNs, with different payloads to tell which one was returned.
                for (int i = 0; i < length; i++)
                {
                    values[i] = nan(i + 1);
                }

                MinMaxBlocksCheck<T>(values, -1);

                // Leading NaNs before the numbers.
                for (int count = length - 1; count >= 0; count--)
                {
                    values[count] = T.CreateTruncating(random.Next(-1000, 1001));
                    MinMaxBlocksCheck<T>(values, count);
                }

                // Subnormal numbers next to zeros and to each other.
                for (int position = 0; position < length; position++)
                {
                    foreach (T subnormal in new[] { epsilon, -epsilon })
                    {
                        values.AsSpan().Fill(T.Zero);
                        values[position] = subnormal;
                        MinMaxBlocksCheck<T>(values, position);

                        values.AsSpan().Fill(-subnormal);
                        values[position] = subnormal;
                        MinMaxBlocksCheck<T>(values, position);
                    }
                }
            }

            // Two zeros of different signs, and two NaNs, at every pair of positions. The other elements are positive or
            // negative, so that a zero is the minimum or the maximum.
            T[] positive = new T[40];
            T[] negative = new T[40];
            for (int i = 0; i < positive.Length; i++)
            {
                positive[i] = T.CreateTruncating(random.Next(1, 1001));
                negative[i] = -positive[i];
            }

            for (int first = 0; first < positive.Length; first++)
            {
                for (int second = 0; second < positive.Length; second++)
                {
                    if (first == second)
                    {
                        continue;
                    }

                    foreach (T[] others in new[] { positive, negative })
                    {
                        T[] values = (T[])others.Clone();
                        values[first] = -T.Zero;
                        values[second] = T.Zero;
                        MinMaxBlocksCheck<T>(values, first);

                        values[(second + 1) % values.Length] = nan(1);
                        MinMaxBlocksCheck<T>(values, first);

                        values = (T[])others.Clone();
                        values[first] = nan(1);
                        values[second] = nan(2);
                        MinMaxBlocksCheck<T>(values, first);
                    }
                }
            }

            // Zeros in different blocks and in the rest after the last block.
            foreach ((int first, int second) in new[] { (0, 70), (17, 33), (33, 66), (64, 71), (70, 71) })
            {
                foreach (T sign in new[] { T.One, -T.One })
                {
                    T[] values = new T[72];
                    values.AsSpan().Fill(sign);

                    values[first] = -T.Zero;
                    values[second] = T.Zero;
                    MinMaxBlocksCheck<T>(values, first);

                    values[first] = T.Zero;
                    values[second] = -T.Zero;
                    MinMaxBlocksCheck<T>(values, first);
                }
            }
        }

        private static void MinMaxBlocksSlices<T>(T first, T second, int maxLength)
            where T : unmanaged, INumber<T>
        {
            Random random = new Random(42);
            T[] values = new T[maxLength + 32];
            foreach (int offset in new[] { 1, 3, 7, 15 })
            {
                foreach (T outside in new[] { first, second })
                {
                    for (int length = 1; length <= maxLength; length += 3)
                    {
                        values.AsSpan().Fill(outside);
                        for (int i = 0; i < length; i++)
                        {
                            values[offset + i] = T.CreateTruncating(random.Next(1, 100));
                        }

                        MinMaxBlocksCheck<T>(values.AsSpan(offset, length), offset);
                    }
                }
            }
        }

        private static void MinMaxBlocksComparers<T>(int length)
            where T : unmanaged, INumber<T>
        {
            Random random = new Random(42);
            T[] values = new T[length];
            for (int i = 0; i < length; i++)
            {
                values[i] = T.CreateTruncating(random.Next(0, 200));
            }

            ReadOnlySpan<T> span = values;
            T min = MinMaxBlocksScalarMin(span);
            T max = MinMaxBlocksScalarMax(span);
            IComparer<T> reverse = Comparer<T>.Create(static (left, right) => right.CompareTo(left));

            MinMaxBlocksAssert(min, span.Min(comparer: null), "Min(null)", length, -1);
            MinMaxBlocksAssert(max, span.Max(comparer: null), "Max(null)", length, -1);
            MinMaxBlocksAssert(min, span.Min(Comparer<T>.Default), "Min(Default)", length, -1);
            MinMaxBlocksAssert(max, span.Max(Comparer<T>.Default), "Max(Default)", length, -1);
            MinMaxBlocksAssert(max, span.Min(reverse), "Min(reverse)", length, -1);
            MinMaxBlocksAssert(min, span.Max(reverse), "Max(reverse)", length, -1);
        }

        // NaN is less than every other value, and of equal elements the first one is the result.
        private static T MinMaxBlocksScalarMin<T>(ReadOnlySpan<T> span)
            where T : INumber<T>
        {
            T result = span[0];
            foreach (T value in span)
            {
                if (!T.IsNaN(result) && (T.IsNaN(value) || value < result))
                {
                    result = value;
                }
            }

            return result;
        }

        private static T MinMaxBlocksScalarMax<T>(ReadOnlySpan<T> span)
            where T : INumber<T>
        {
            T result = span[0];
            foreach (T value in span)
            {
                if (!T.IsNaN(value) && (T.IsNaN(result) || value > result))
                {
                    result = value;
                }
            }

            return result;
        }

        private static void MinMaxBlocksCheck<T>(ReadOnlySpan<T> span, int position)
            where T : unmanaged, INumber<T>
        {
            MinMaxBlocksAssert(MinMaxBlocksScalarMin(span), span.Min(), "Min", span.Length, position);
            MinMaxBlocksAssert(MinMaxBlocksScalarMax(span), span.Max(), "Max", span.Length, position);
        }

        // Compares the bits, which tells zeros of different signs and different NaNs apart.
        private static void MinMaxBlocksAssert<T>(T expected, T actual, string operation, int length, int position)
            where T : unmanaged
        {
            ReadOnlySpan<byte> expectedBits = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in expected));
            ReadOnlySpan<byte> actualBits = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in actual));
            if (!expectedBits.SequenceEqual(actualBits))
            {
                Assert.Fail($"{operation} of {typeof(T).Name}, length {length}, position {position}: expected {expected} (0x{Convert.ToHexString(expectedBits)}), got {actual} (0x{Convert.ToHexString(actualBits)}).");
            }
        }
    }
}
