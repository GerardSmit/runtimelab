// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace System
{
    // A single minimum or maximum of vectors depends on the one before it, which leaves most of the processor idle. These helpers
    // work on blocks of four vectors, and leave the elements after the last block to their callers.
    public static partial class MemoryExtensions
    {
        /// <summary>
        /// Combines a vector with the blocks at the start of a span.
        /// </summary>
        /// <param name="best">The minimum or the maximum so far.</param>
        /// <param name="data">The elements. On return, the ones after the last block.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<T> MinMaxIntegerBlocks<T, TMinMax>(Vector128<T> best, ref ReadOnlySpan<T> data)
            where T : struct, IBinaryInteger<T>
            where TMinMax : IMinMaxCalc<T>
        {
            if (data.Length < 4 * Vector128<T>.Count)
            {
                return best;
            }

            Vector128<T> best1 = best;
            Vector128<T> best2 = best;
            Vector128<T> best3 = best;
            do
            {
                best = TMinMax.Compare(best, Vector128.Create(data));
                best1 = TMinMax.Compare(best1, Vector128.Create(data.Slice(Vector128<T>.Count)));
                best2 = TMinMax.Compare(best2, Vector128.Create(data.Slice(2 * Vector128<T>.Count)));
                best3 = TMinMax.Compare(best3, Vector128.Create(data.Slice(3 * Vector128<T>.Count)));
                data = data.Slice(4 * Vector128<T>.Count);
            }
            while (data.Length >= 4 * Vector128<T>.Count);

            return TMinMax.Compare(TMinMax.Compare(best, best1), TMinMax.Compare(best2, best3));
        }

        /// <summary>
        /// Looks for the minimum or the maximum in the blocks at the start of a span of floating-point numbers, with the order of
        /// their default comparer.
        /// </summary>
        /// <param name="span">The elements, at least one.</param>
        /// <param name="value">On entry the first element, on return the minimum or the maximum of the elements that were looked at.</param>
        /// <returns>The number of elements that were looked at. This is one for all other types.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int MinMaxFloatBlocks<T, TDirection>(ReadOnlySpan<T> span, ref T value)
            where TDirection : struct, IMinMaxDirection
        {
            if (typeof(T) == typeof(float))
            {
                return MinMaxFloatBlocks(Unsafe.BitCast<ReadOnlySpan<T>, ReadOnlySpan<float>>(span), TDirection.CompareResult(1), ref Unsafe.As<T, float>(ref value));
            }

            if (typeof(T) == typeof(double))
            {
                return MinMaxFloatBlocks(Unsafe.BitCast<ReadOnlySpan<T>, ReadOnlySpan<double>>(span), TDirection.CompareResult(1), ref Unsafe.As<T, double>(ref value));
            }

            return 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int MinMaxFloatBlocks<T>(ReadOnlySpan<T> span, bool max, ref T value)
            where T : struct, IFloatingPointIeee754<T>
        {
            int blockLength = 4 * Vector128<T>.Count;
            if (!Vector128.IsHardwareAccelerated || span.Length < blockLength)
            {
                return 1;
            }

            ref T start = ref MemoryMarshal.GetReference(span);
            Vector128<T> best0 = Vector128.Create(value);
            Vector128<T> best1 = best0;
            Vector128<T> best2 = best0;
            Vector128<T> best3 = best0;
            nuint i = 0;
            nuint lastBlock = (nuint)(span.Length - blockLength);
            do
            {
                Vector128<T> next0 = Vector128.LoadUnsafe(ref start, i);
                Vector128<T> next1 = Vector128.LoadUnsafe(ref start, i + (nuint)Vector128<T>.Count);
                Vector128<T> next2 = Vector128.LoadUnsafe(ref start, i + (nuint)(2 * Vector128<T>.Count));
                Vector128<T> next3 = Vector128.LoadUnsafe(ref start, i + (nuint)(3 * Vector128<T>.Count));

                // What the instructions of the processors return for a NaN differs.
                Vector128<T> isNumber = Vector128.Equals(next0, next0) & Vector128.Equals(next1, next1) & Vector128.Equals(next2, next2) & Vector128.Equals(next3, next3);
                if (isNumber.AsByte() != Vector128<byte>.AllBitsSet)
                {
                    if (!max)
                    {
                        // A NaN is less than all numbers.
                        foreach (T next in span.Slice((int)i))
                        {
                            if (T.IsNaN(next))
                            {
                                value = next;
                                return span.Length;
                            }
                        }
                    }

                    break;
                }

                best0 = MinMax(best0, next0, max);
                best1 = MinMax(best1, next1, max);
                best2 = MinMax(best2, next2, max);
                best3 = MinMax(best3, next3, max);
                i += (nuint)blockLength;
            }
            while (i <= lastBlock);

            if (i == 0)
            {
                return 1;
            }

            best0 = MinMax(MinMax(best0, best1, max), MinMax(best2, best3, max), max);
            value = best0[0];
            for (int j = 1; j < Vector128<T>.Count; j++)
            {
                if (max ? best0[j] > value : best0[j] < value)
                {
                    value = best0[j];
                }
            }

            if (value == T.Zero)
            {
                // Zeros are equal, but can have different signs. The result is the first of them.
                int firstZero = span.IndexOf(value);
                if (firstZero >= 0)
                {
                    value = span[firstZero];
                }
            }

            return (int)i;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static Vector128<T> MinMax(Vector128<T> left, Vector128<T> right, bool max) =>
                max ? Vector128.MaxNative(left, right) : Vector128.MinNative(left, right);
        }
    }
}
