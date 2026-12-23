// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Xunit;

namespace System.Linq.Tests
{
    // Min and Max over arrays and lists of numbers look at several elements at once. The delegates that are passed around
    // bind to the Enumerable overload of the element type, because Min and Max on an array would bind to MemoryExtensions.
    public class MinMaxBlocksTests : EnumerableTests
    {
        // The vectorized paths work on blocks of four 128-bit vectors: 64 elements of one byte, 32 of two bytes, 16 of four
        // bytes and 8 of eight bytes. The lengths cover less than a block, exactly one, one and a rest, and two.
        [Fact]
        public void Byte_ExtremeAtEveryPosition() =>
            Integers<byte>(Enumerable.Range(1, 100).Concat(new[] { 111, 112, 127, 128, 143, 144, 145 }), Enumerable.Min, Enumerable.Max);

        [Fact]
        public void SByte_ExtremeAtEveryPosition() =>
            Integers<sbyte>(Enumerable.Range(1, 70).Concat(new[] { 79, 80, 81, 95, 96, 111, 112, 127, 128, 143, 144, 145 }), Enumerable.Min, Enumerable.Max);

        [Fact]
        public void TwoByteTypes_ExtremeAtEveryPosition()
        {
            Integers<short>(Enumerable.Range(1, 80), Enumerable.Min, Enumerable.Max);
            Integers<ushort>(Enumerable.Range(1, 80), Enumerable.Min, Enumerable.Max);
            Integers<char>(Enumerable.Range(1, 80), Enumerable.Min, Enumerable.Max);
        }

        [Fact]
        public void LargerIntegerTypes_ExtremeAtEveryPosition()
        {
            Integers<int>(Enumerable.Range(1, 45), Enumerable.Min, Enumerable.Max);
            Integers<uint>(Enumerable.Range(1, 45), Enumerable.Min, Enumerable.Max);
            Integers<long>(Enumerable.Range(1, 45), Enumerable.Min, Enumerable.Max);
            Integers<ulong>(Enumerable.Range(1, 45), Enumerable.Min, Enumerable.Max);
            Integers<nint>(Enumerable.Range(1, 45), Enumerable.Min, Enumerable.Max);
            Integers<nuint>(Enumerable.Range(1, 45), Enumerable.Min, Enumerable.Max);
        }

        [Fact]
        public void UnsignedTopBit_IsLarger()
        {
            TopBit<byte>(0x80, Enumerable.Min, Enumerable.Max);
            TopBit<ushort>(0x8000, Enumerable.Min, Enumerable.Max);
            TopBit<char>((char)0x8000, Enumerable.Min, Enumerable.Max);
            TopBit<uint>(0x8000_0000, Enumerable.Min, Enumerable.Max);
            TopBit<ulong>(0x8000_0000_0000_0000, Enumerable.Min, Enumerable.Max);
        }

        [Fact]
        public void NotVectorizedTypes_ExtremeAtEveryPosition()
        {
            Extremes<Half>(new[] { 40 }, static random => (Half)random.Next(-1000, 1001), Enumerable.Min, Enumerable.Max);
            Extremes<decimal>(new[] { 40 }, static random => random.Next(-1000, 1001), Enumerable.Min, Enumerable.Max);
        }

        [Fact]
        public void Float_MatchesScalarOrder() =>
            FloatingPoint<float>(static payload => BitConverter.Int32BitsToSingle(0x7FC00000 | payload), float.Epsilon, Enumerable.Min, Enumerable.Max);

        [Fact]
        public void Double_MatchesScalarOrder() =>
            FloatingPoint<double>(static payload => BitConverter.Int64BitsToDouble(0x7FF8000000000000 | (long)payload), double.Epsilon, Enumerable.Min, Enumerable.Max);

        [Fact]
        public void List_IgnoresElementsBeyondCount()
        {
            for (int length = 1; length <= 80; length++)
            {
                // Removing elements of a value type leaves them in the array of the list.
                List<int> ints = new List<int>(Enumerable.Repeat(1, length));
                ints.AddRange(new[] { int.MinValue, int.MaxValue, int.MinValue, int.MaxValue });
                ints.RemoveRange(length, 4);

                AssertSame(1, Enumerable.Min(ints), "Min of list", length, -1);
                AssertSame(1, Enumerable.Max(ints), "Max of list", length, -1);

                List<float> floats = new List<float>(Enumerable.Repeat(1f, length));
                floats.AddRange(new[] { float.NaN, float.PositiveInfinity, float.NaN, float.PositiveInfinity });
                floats.RemoveRange(length, 4);

                AssertSame(1f, Enumerable.Min(floats), "Min of list", length, -1);
                AssertSame(1f, Enumerable.Max(floats), "Max of list", length, -1);
            }
        }

        [Fact]
        public void Comparers_LongInputs()
        {
            Comparers<byte>(200);
            Comparers<ushort>(200);
            Comparers<int>(200);
            Comparers<ulong>(200);
            Comparers<float>(200);
            Comparers<double>(200);
        }

        private static void Integers<T>(IEnumerable<int> lengths, Func<IEnumerable<T>, T> min, Func<IEnumerable<T>, T> max)
            where T : unmanaged, INumber<T>, IMinMaxValue<T> =>
            Extremes<T>(lengths, static random =>
            {
                T value = T.CreateTruncating(random.NextInt64(long.MinValue, long.MaxValue));

                // MinValue and MaxValue are kept for the element that has to be found.
                return value == T.MinValue || value == T.MaxValue ? T.One : value;
            }, min, max);

        private static void Extremes<T>(IEnumerable<int> lengths, Func<Random, T> next, Func<IEnumerable<T>, T> min, Func<IEnumerable<T>, T> max)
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

                Check(values, -1, min, max);

                // All other elements are strictly between MinValue and MaxValue, so the planted one is the expected result.
                List<T> list = new List<T>(values);
                for (int position = 0; position < length; position++)
                {
                    T original = values[position];

                    values[position] = list[position] = T.MinValue;
                    AssertSame(T.MinValue, min(values), "Min of array", length, position);
                    AssertSame(T.MinValue, min(list), "Min of list", length, position);

                    values[position] = list[position] = T.MaxValue;
                    AssertSame(T.MaxValue, max(values), "Max of array", length, position);
                    AssertSame(T.MaxValue, max(list), "Max of list", length, position);

                    values[position] = list[position] = original;
                }
            }
        }

        private static void TopBit<T>(T topBit, Func<IEnumerable<T>, T> min, Func<IEnumerable<T>, T> max)
            where T : unmanaged, INumber<T>
        {
            T[] values = new T[150];
            for (int position = 0; position < values.Length; position++)
            {
                values.AsSpan().Fill(topBit - T.One);
                values[position] = topBit;
                Check(values, position, min, max);

                values.AsSpan().Fill(topBit);
                values[position] = topBit - T.One;
                Check(values, position, min, max);
            }
        }

        private static void FloatingPoint<T>(Func<int, T> nan, T epsilon, Func<IEnumerable<T>, T> min, Func<IEnumerable<T>, T> max)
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

                Check(values, -1, min, max);

                for (int position = 0; position < length; position++)
                {
                    T original = values[position];
                    foreach (T special in new[] { T.MinValue, T.MaxValue, T.NegativeInfinity, T.PositiveInfinity, nan(position + 1) })
                    {
                        values[position] = special;
                        Check(values, position, min, max);
                    }

                    values[position] = original;
                }

                // Only NaNs, with different payloads to tell which one was returned.
                for (int i = 0; i < length; i++)
                {
                    values[i] = nan(i + 1);
                }

                Check(values, -1, min, max);

                // Leading NaNs before the numbers.
                for (int count = length - 1; count >= 0; count--)
                {
                    values[count] = T.CreateTruncating(random.Next(-1000, 1001));
                    Check(values, count, min, max);
                }

                // Subnormal numbers next to zeros and to each other.
                for (int position = 0; position < length; position++)
                {
                    foreach (T subnormal in new[] { epsilon, -epsilon })
                    {
                        values.AsSpan().Fill(T.Zero);
                        values[position] = subnormal;
                        Check(values, position, min, max);

                        values.AsSpan().Fill(-subnormal);
                        values[position] = subnormal;
                        Check(values, position, min, max);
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
                        Check(values, first, min, max);

                        values[(second + 1) % values.Length] = nan(1);
                        Check(values, first, min, max);

                        values = (T[])others.Clone();
                        values[first] = nan(1);
                        values[second] = nan(2);
                        Check(values, first, min, max);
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
                    Check(values, first, min, max);

                    values[first] = T.Zero;
                    values[second] = -T.Zero;
                    Check(values, first, min, max);
                }
            }
        }

        private static void Comparers<T>(int length)
            where T : unmanaged, INumber<T>
        {
            Random random = new Random(42);
            T[] values = new T[length];
            for (int i = 0; i < length; i++)
            {
                values[i] = T.CreateTruncating(random.Next(0, 200));
            }

            T min = ScalarMin<T>(values);
            T max = ScalarMax<T>(values);
            IComparer<T> reverse = Comparer<T>.Create(static (left, right) => right.CompareTo(left));

            foreach (IEnumerable<T> source in new IEnumerable<T>[] { values, new List<T>(values) })
            {
                AssertSame(min, Enumerable.Min(source, comparer: null), "Min(null)", length, -1);
                AssertSame(max, Enumerable.Max(source, comparer: null), "Max(null)", length, -1);
                AssertSame(min, Enumerable.Min(source, Comparer<T>.Default), "Min(Default)", length, -1);
                AssertSame(max, Enumerable.Max(source, Comparer<T>.Default), "Max(Default)", length, -1);
                AssertSame(max, Enumerable.Min(source, reverse), "Min(reverse)", length, -1);
                AssertSame(min, Enumerable.Max(source, reverse), "Max(reverse)", length, -1);
            }
        }

        // NaN is less than every other value, and of equal elements the first one is the result.
        private static T ScalarMin<T>(ReadOnlySpan<T> span)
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

        private static T ScalarMax<T>(ReadOnlySpan<T> span)
            where T : INumber<T>
        {
            T result = span[0];
            foreach (T value in span)
            {
                // Unlike MemoryExtensions.Max, Enumerable.Max returns the last element if all are NaN.
                if (T.IsNaN(result) || value > result)
                {
                    result = value;
                }
            }

            return result;
        }

        private static void Check<T>(T[] array, int position, Func<IEnumerable<T>, T> min, Func<IEnumerable<T>, T> max)
            where T : unmanaged, INumber<T>
        {
            List<T> list = new List<T>(array);
            T expectedMin = ScalarMin<T>(array);
            T expectedMax = ScalarMax<T>(array);

            AssertSame(expectedMin, min(array), "Min of array", array.Length, position);
            AssertSame(expectedMin, min(list), "Min of list", array.Length, position);
            AssertSame(expectedMax, max(array), "Max of array", array.Length, position);
            AssertSame(expectedMax, max(list), "Max of list", array.Length, position);
        }

        // Compares the bits, which tells zeros of different signs and different NaNs apart.
        private static void AssertSame<T>(T expected, T actual, string operation, int length, int position)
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
