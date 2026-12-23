// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

#pragma warning disable CA1822 // NAOT-LLVM: "Default" stands for an instance, so the methods of "DefaultHelper" are not static

namespace System.Collections.Generic
{
    internal partial class ArraySortHelper<T>
    {
        private static readonly ArraySortHelper<T> s_defaultArraySortHelper = new ArraySortHelper<T>();

        public static DefaultHelper Default => default; // NAOT-LLVM: see "DefaultHelper"

        // NAOT-LLVM: The compiler can replace the body of "Sort" with a call of the same method of
        // "GenericArraySortHelper", which compares without a delegate, as CoreCLR does. It does so for value types that
        // implement "IComparable<T>", except in shared generic code and when optimizing for size. That allocates the
        // helper instead of the delegate. "BinarySearch" allocates neither.
        public readonly struct DefaultHelper
        {
            [Intrinsic]
            public void Sort(Span<T> keys, IComparer<T>? comparer) => s_defaultArraySortHelper.Sort(keys, comparer);

            public int BinarySearch(T[] array, int index, int length, T value, IComparer<T>? comparer) =>
                s_defaultArraySortHelper.BinarySearch(array, index, length, value, comparer);
        }
    }

    internal partial class ArraySortHelper<TKey, TValue>
    {
        private static readonly ArraySortHelper<TKey, TValue> s_defaultArraySortHelper = new ArraySortHelper<TKey, TValue>();

        public static DefaultHelper Default => default; // NAOT-LLVM: see "DefaultHelper"

        // NAOT-LLVM: See the other "DefaultHelper" above.
        public readonly struct DefaultHelper
        {
            [Intrinsic]
            public void Sort(Span<TKey> keys, Span<TValue> values, IComparer<TKey>? comparer) =>
                s_defaultArraySortHelper.Sort(keys, values, comparer);
        }
    }
}
