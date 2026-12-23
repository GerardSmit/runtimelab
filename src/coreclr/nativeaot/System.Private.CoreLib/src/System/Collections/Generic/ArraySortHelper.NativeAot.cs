// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

namespace System.Collections.Generic
{
    // NAOT-LLVM: The helpers are behind interfaces, so that the compiler can replace the body of "CreateArraySortHelper"
    // to return "GenericArraySortHelper", which compares without a delegate, as CoreCLR does. The compiler does so for
    // value types that implement "IComparable<T>", except in shared generic code.
    internal interface IArraySortHelper<TKey>
    {
        void Sort(Span<TKey> keys, IComparer<TKey>? comparer);
        int BinarySearch(TKey[] keys, int index, int length, TKey value, IComparer<TKey>? comparer);
    }

    internal partial class ArraySortHelper<T>
        : IArraySortHelper<T>
    {
        private static readonly IArraySortHelper<T> s_defaultArraySortHelper = CreateArraySortHelper();

        public static IArraySortHelper<T> Default
        {
            get
            {
                return s_defaultArraySortHelper;
            }
        }

#pragma warning disable CA1859 // The compiler can return another implementation
        [Intrinsic]
        private static IArraySortHelper<T> CreateArraySortHelper() => new ArraySortHelper<T>();
#pragma warning restore CA1859
    }

    internal partial class GenericArraySortHelper<T>
        : IArraySortHelper<T>
    {
    }

    internal interface IArraySortHelper<TKey, TValue>
    {
        void Sort(Span<TKey> keys, Span<TValue> values, IComparer<TKey>? comparer);
    }

    internal partial class ArraySortHelper<TKey, TValue>
        : IArraySortHelper<TKey, TValue>
    {
        private static readonly IArraySortHelper<TKey, TValue> s_defaultArraySortHelper = CreateArraySortHelper();

        public static IArraySortHelper<TKey, TValue> Default
        {
            get
            {
                return s_defaultArraySortHelper;
            }
        }

#pragma warning disable CA1859 // The compiler can return another implementation
        [Intrinsic]
        private static IArraySortHelper<TKey, TValue> CreateArraySortHelper() => new ArraySortHelper<TKey, TValue>();
#pragma warning restore CA1859
    }

    internal partial class GenericArraySortHelper<TKey, TValue>
        : IArraySortHelper<TKey, TValue>
    {
    }
}
