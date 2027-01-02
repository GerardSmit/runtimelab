// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// What the source files from System.Private.CoreLib use of the rest of it.

using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;

namespace NativeAot.Interpreter
{
    /// <summary>The compiler looks at the types of this assembly with this as their type argument.</summary>
    internal struct AnyStruct { }
}

namespace System
{
    internal enum ExceptionArgument
    {
        action, array, arrayIndex, capacity, collection, comparison, converter, count, dictionary, index, info, item, key, match, other, value, startIndex, obj, type,
    }

    internal enum ExceptionResource
    {
        Arg_ArrayPlusOffTooSmall, Arg_NonZeroLowerBound, Arg_RankMultiDimNotSupported, ArgumentOutOfRange_BiggerThanCollection, ArgumentOutOfRange_IndexMustBeLessOrEqual,
        ArgumentOutOfRange_ListInsert, ArgumentOutOfRange_NeedNonNegNum, ArgumentOutOfRange_SmallCapacity, Argument_InvalidOffLen, InvalidOperation_IncompatibleComparer,
        NotSupported_KeyCollectionSet, NotSupported_ValueCollectionSet, Serialization_MissingKeys, Serialization_NullKey,
    }

    internal static class SR
    {
        public const string Arg_NonZeroLowerBound = "The lower bound of target array must be zero.";
        public const string Arg_RankMultiDimNotSupported = "Only single dimensional arrays are supported for the requested action.";
        public const string ArgumentOutOfRange_IndexMustBeLessOrEqual = "Index was out of range.";
        public const string Argument_IncompatibleArrayType = "Target array type is not compatible with the type of items in the collection.";
        public const string Argument_InvalidOffLen = "Offset and length were out of bounds for the array.";
        public const string InvalidOperation_EmptyQueue = "Queue empty.";
        public const string InvalidOperation_EmptyStack = "Stack empty.";
        public const string InvalidOperation_EnumFailedVersion = "Collection was modified; enumeration operation may not execute.";
        public const string InvalidOperation_EnumNotStarted = "Enumeration has not started. Call MoveNext.";
        public const string InvalidOperation_EnumEnded = "Enumeration already finished.";
    }

    internal static class ThrowHelper
    {
        internal static void IfNullAndNullsAreIllegalThenThrow<T>(object value, ExceptionArgument argName)
        {
            if (value == null)
                throw new ArgumentNullException(argName.ToString());
        }

        [DoesNotReturn] internal static void ThrowAddingDuplicateWithKeyArgumentException<T>(T key) => throw new ArgumentException($"An item with the same key has already been added. Key: {key}");
        [DoesNotReturn] internal static void ThrowArgumentException(ExceptionResource resource) => throw new ArgumentException(resource.ToString());
        [DoesNotReturn] internal static void ThrowArgumentException(ExceptionResource resource, ExceptionArgument argument) => throw new ArgumentException(resource.ToString(), argument.ToString());
        [DoesNotReturn] internal static void ThrowArgumentException_Argument_IncompatibleArrayType() => throw new ArgumentException(SR.Argument_IncompatibleArrayType);
        [DoesNotReturn] internal static void ThrowArgumentNullException(ExceptionArgument argument) => throw new ArgumentNullException(argument.ToString());
        [DoesNotReturn] internal static void ThrowArgumentOutOfRangeException(ExceptionArgument argument) => throw new ArgumentOutOfRangeException(argument.ToString());
        [DoesNotReturn] internal static void ThrowArgumentOutOfRangeException(ExceptionArgument argument, ExceptionResource resource) => throw new ArgumentOutOfRangeException(argument.ToString(), resource.ToString());
        [DoesNotReturn] internal static void ThrowArgumentOutOfRange_IndexMustBeLessException() => throw new ArgumentOutOfRangeException("index");
        [DoesNotReturn] internal static void ThrowArgumentOutOfRange_IndexMustBeLessOrEqualException() => throw new ArgumentOutOfRangeException("index");
        [DoesNotReturn] internal static void ThrowCountArgumentOutOfRange_ArgumentOutOfRange_Count() => throw new ArgumentOutOfRangeException("count");
        [DoesNotReturn] internal static void ThrowIndexArgumentOutOfRange_NeedNonNegNumException() => throw new ArgumentOutOfRangeException("index");
        [DoesNotReturn] internal static void ThrowStartIndexArgumentOutOfRange_ArgumentOutOfRange_IndexMustBeLess() => throw new ArgumentOutOfRangeException("startIndex");
        [DoesNotReturn] internal static void ThrowStartIndexArgumentOutOfRange_ArgumentOutOfRange_IndexMustBeLessOrEqual() => throw new ArgumentOutOfRangeException("startIndex");
        [DoesNotReturn] internal static void ThrowInvalidOperationException(ExceptionResource resource) => throw new InvalidOperationException(resource.ToString());
        [DoesNotReturn] internal static void ThrowInvalidOperationException_ConcurrentOperationsNotSupported() => throw new InvalidOperationException("The collection was changed by more than one thread.");
        [DoesNotReturn] internal static void ThrowInvalidOperationException_InvalidOperation_EnumFailedVersion() => throw new InvalidOperationException(SR.InvalidOperation_EnumFailedVersion);
        [DoesNotReturn] internal static void ThrowInvalidOperationException_InvalidOperation_EnumOpCantHappen() => throw new InvalidOperationException("Enumeration has either not started or has already finished.");
        [DoesNotReturn] internal static void ThrowKeyNotFoundException<T>(T key) => throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");
        [DoesNotReturn] internal static void ThrowNotSupportedException(ExceptionResource resource) => throw new NotSupportedException(resource.ToString());
        [DoesNotReturn] internal static void ThrowSerializationException(ExceptionResource resource) => throw new SerializationException(resource.ToString());
        [DoesNotReturn] internal static void ThrowWrongKeyTypeArgumentException<T>(T key, Type targetType) => throw new ArgumentException($"The value \"{key}\" is not of type \"{targetType}\".", nameof(key));
        [DoesNotReturn] internal static void ThrowWrongValueTypeArgumentException<T>(T value, Type targetType) => throw new ArgumentException($"The value \"{value}\" is not of type \"{targetType}\".", nameof(value));
    }
}

namespace System.Collections
{
    internal static class HashHelpers
    {
        public const uint HashCollisionThreshold = 100;
        private static readonly ConditionalWeakTable<object, SerializationInfo> s_serializationInfoTable = new();
        private static readonly int[] s_primes = [3, 7, 11, 17, 23, 29, 37, 47, 59, 71, 89, 107, 131, 163, 197, 239, 293, 353, 431, 521, 631, 761, 919, 1103, 1327, 1597, 1931, 2333, 2801, 3371, 4049, 4861, 5839, 7013, 8419, 10103, 12143, 14591, 17519, 21023, 25229, 30293, 36353, 43627, 52361, 62851, 75431, 90523, 108631, 130363, 156437, 187751, 225307, 270371, 324449, 389357, 467237, 560689, 672827, 807403, 968897, 1162687, 1395263, 1674319, 2009191, 2411033, 2893249, 3471899, 4166287, 4999559, 5999471, 7199369];

        public static ConditionalWeakTable<object, SerializationInfo> SerializationInfoTable => s_serializationInfoTable;

        public static int GetPrime(int min)
        {
            foreach (int prime in s_primes)
            {
                if (prime >= min)
                    return prime;
            }
            for (int i = min | 1; ; i += 2)
            {
                bool isPrime = true;
                for (int divisor = 3; (long)divisor * divisor <= i && isPrime; divisor += 2)
                    isPrime = i % divisor != 0;
                if (isPrime)
                    return i;
            }
        }

        public static int ExpandPrime(int oldSize) => GetPrime(2 * oldSize);
    }
}

namespace System.Collections.Generic
{
    internal class NonRandomizedStringEqualityComparer
    {
        internal static IEqualityComparer<string> GetStringComparer(object comparer) => null;
        internal IEqualityComparer<string> GetUnderlyingEqualityComparer() => null;
        internal IEqualityComparer<string> GetRandomizedEqualityComparer() => null;
    }

    internal interface IInternalStringEqualityComparer : IEqualityComparer<string>
    {
        IEqualityComparer<string> GetUnderlyingEqualityComparer();
        internal static IEqualityComparer<string> GetUnderlyingEqualityComparer(IEqualityComparer<string> comparer) => comparer;
    }

    internal static class GenericEmptyEnumerator<T>
    {
        public static IEnumerator<T> Instance => new List<T>.Enumerator();
    }

    internal static class SZGenericArrayEnumerator<T>
    {
        public static IEnumerator<T> Empty => GenericEmptyEnumerator<T>.Instance;
    }

    internal static class ArrayExtensions
    {
        extension(Array)
        {
            internal static void Sort<T>(T[] array, int index, int length, IComparer<T> comparer) => NativeAot.Interpreter.Methods.Array.Sort(array, index, length, comparer);
            internal static int BinarySearch<T>(T[] array, int index, int length, T value, IComparer<T> comparer) => NativeAot.Interpreter.Methods.Array.BinarySearch(array, index, length, value, comparer);
        }
    }

    internal static class ArraySortHelper<T>
    {
        public static void Sort(Span<T> keys, Comparison<T> comparison)
        {
            T[] array = keys.ToArray();
            NativeAot.Interpreter.Methods.Array.Sort(array, comparison);
            new ReadOnlySpan<T>(array).CopyTo(keys);
        }
    }

    internal static class EnumerableHelpers
    {
        internal static IEnumerator<T> GetEmptyEnumerator<T>() => ((IEnumerable<T>)new List<T>()).GetEnumerator();

        internal static T[] ToArray<T>(IEnumerable<T> source, out int length)
        {
            List<T> list = new List<T>(source);
            length = list.Count;
            return list.ToArray();
        }
    }

    public abstract class EqualityComparer<T> : IEqualityComparer, IEqualityComparer<T>
    {
        public static EqualityComparer<T> Default { get; } = new DefaultComparer();

        public static EqualityComparer<T> Create(Func<T, T, bool> equals, Func<T, int> getHashCode = null) => new DelegateComparer { _equals = equals, _getHashCode = getHashCode };

        public abstract bool Equals(T x, T y);
        public abstract int GetHashCode(T obj);
        int IEqualityComparer.GetHashCode(object obj) => obj == null ? 0 : GetHashCode((T)obj);
        bool IEqualityComparer.Equals(object x, object y) => x == y || (x != null && y != null && Equals((T)x, (T)y));

        private sealed class DefaultComparer : EqualityComparer<T>
        {
            public override bool Equals(T x, T y) => x == null ? y == null : y != null && (x is IEquatable<T> equatable ? equatable.Equals(y) : x.Equals(y));
            public override int GetHashCode(T obj) => obj == null ? 0 : obj.GetHashCode();
        }

        private sealed class DelegateComparer : EqualityComparer<T>
        {
            public Func<T, T, bool> _equals;
            public Func<T, int> _getHashCode;
            public override bool Equals(T x, T y) => _equals(x, y);
            public override int GetHashCode(T obj) => _getHashCode == null ? throw new NotSupportedException() : _getHashCode(obj);
        }
    }

    public abstract class Comparer<T> : IComparer, IComparer<T>
    {
        public static Comparer<T> Default { get; } = new DefaultComparer();

        public static Comparer<T> Create(Comparison<T> comparison) => new ComparisonComparer { _comparison = comparison };

        public abstract int Compare(T x, T y);
        int IComparer.Compare(object x, object y) => x == null ? (y == null ? 0 : -1) : y == null ? 1 : Compare((T)x, (T)y);

        private sealed class DefaultComparer : Comparer<T>
        {
            public override int Compare(T x, T y) =>
                x == null ? (y == null ? 0 : -1) : y == null ? 1
                : x is IComparable<T> comparable ? comparable.CompareTo(y)
                : x is IComparable other ? other.CompareTo(y) : throw new ArgumentException("At least one object must implement IComparable.");
        }

        private sealed class ComparisonComparer : Comparer<T>
        {
            public Comparison<T> _comparison;
            public override int Compare(T x, T y) => _comparison(x, y);
        }
    }

    internal sealed class ICollectionDebugView<T> { }
    internal sealed class IDictionaryDebugView<K, V> { }
    internal sealed class DictionaryKeyCollectionDebugView<K, V> { }
    internal sealed class DictionaryValueCollectionDebugView<K, V> { }
    internal sealed class QueueDebugView<T> { }
    internal sealed class StackDebugView<T> { }
}

namespace System.Runtime.CompilerServices
{
    internal sealed class IntrinsicAttribute : Attribute { }
}

namespace System.Runtime.InteropServices
{
    internal static class CollectionsMarshal
    {
        public static Span<T> AsSpan<T>(List<T> list) => NativeAot.Interpreter.Methods.CollectionsMarshal.AsSpan(list);
    }
}
