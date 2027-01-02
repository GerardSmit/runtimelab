// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NativeAot.Interpreter.Methods
{
    // The generic methods of classes of the app that are not generic themselves. The interpreter calls these instead if
    // a type argument is a struct of a loaded assembly.

    public static class Array
    {
        public static T[] Empty<T>() => EmptyArray<T>.Value;
        private static class EmptyArray<T> { public static readonly T[] Value = new T[0]; }

        public static void Resize<T>(ref T[] array, int newSize)
        {
            T[] result = new T[newSize];
            if (array != null)
                global::System.Array.Copy(array, 0, result, 0, Math.Min(newSize, array.Length));
            array = result;
        }

        public static int IndexOf<T>(T[] array, T value) => IndexOf(array, value, 0, array.Length);
        public static int IndexOf<T>(T[] array, T value, int startIndex) => IndexOf(array, value, startIndex, array.Length - startIndex);
        public static int IndexOf<T>(T[] array, T value, int startIndex, int count)
        {
            EqualityComparer<T> comparer = EqualityComparer<T>.Default;
            for (int i = startIndex; i < startIndex + count; i++)
            {
                if (comparer.Equals(array[i], value))
                    return i;
            }
            return -1;
        }

        public static int LastIndexOf<T>(T[] array, T value, int startIndex, int count)
        {
            EqualityComparer<T> comparer = EqualityComparer<T>.Default;
            for (int i = startIndex; i > startIndex - count; i--)
            {
                if (comparer.Equals(array[i], value))
                    return i;
            }
            return -1;
        }

        public static void Fill<T>(T[] array, T value)
        {
            for (int i = 0; i < array.Length; i++)
                array[i] = value;
        }

        public static void Reverse<T>(T[] array) => Reverse(array, 0, array.Length);
        public static void Reverse<T>(T[] array, int index, int length)
        {
            for (int low = index, high = index + length - 1; low < high; low++, high--)
                (array[low], array[high]) = (array[high], array[low]);
        }

        public static TOutput[] ConvertAll<TInput, TOutput>(TInput[] array, Converter<TInput, TOutput> converter)
        {
            TOutput[] result = new TOutput[array.Length];
            for (int i = 0; i < array.Length; i++)
                result[i] = converter(array[i]);
            return result;
        }

        public static void ForEach<T>(T[] array, Action<T> action)
        {
            foreach (T item in array)
                action(item);
        }

        public static int FindIndex<T>(T[] array, Predicate<T> match)
        {
            for (int i = 0; i < array.Length; i++)
            {
                if (match(array[i]))
                    return i;
            }
            return -1;
        }

        public static T Find<T>(T[] array, Predicate<T> match) => FindIndex(array, match) is int index && index >= 0 ? array[index] : default;
        public static bool Exists<T>(T[] array, Predicate<T> match) => FindIndex(array, match) >= 0;

        public static int BinarySearch<T>(T[] array, int index, int length, T value, IComparer<T> comparer)
        {
            comparer ??= Comparer<T>.Default;
            int low = index, high = index + length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                int order = comparer.Compare(array[middle], value);
                if (order == 0)
                    return middle;
                if (order < 0)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return ~low;
        }

        public static void Sort<T>(T[] array) => Sort(array, 0, array.Length, null);
        public static void Sort<T>(T[] array, IComparer<T> comparer) => Sort(array, 0, array.Length, comparer);
        public static void Sort<T>(T[] array, Comparison<T> comparison) => Sort(array, 0, array.Length, Comparer<T>.Create(comparison));
        public static void Sort<T>(T[] array, int index, int length, IComparer<T> comparer)
        {
            // Heap sort: short, and never slow.
            comparer ??= Comparer<T>.Default;
            for (int i = length / 2 - 1; i >= 0; i--)
                Sink(array, index, i, length, comparer);
            for (int end = length - 1; end > 0; end--)
            {
                (array[index], array[index + end]) = (array[index + end], array[index]);
                Sink(array, index, 0, end, comparer);
            }
        }

        private static void Sink<T>(T[] array, int start, int root, int length, IComparer<T> comparer)
        {
            T value = array[start + root];
            while (2 * root + 1 < length)
            {
                int child = 2 * root + 1;
                if (child + 1 < length && comparer.Compare(array[start + child], array[start + child + 1]) < 0)
                    child++;
                if (comparer.Compare(value, array[start + child]) >= 0)
                    break;
                array[start + root] = array[start + child];
                root = child;
            }
            array[start + root] = value;
        }
    }

    public static class MemoryExtensions
    {
        public static Span<T> AsSpan<T>(T[] array) => new Span<T>(array);
        public static Span<T> AsSpan<T>(T[] array, int start) => new Span<T>(array, start, (array?.Length ?? 0) - start);
        public static Span<T> AsSpan<T>(T[] array, int start, int length) => new Span<T>(array, start, length);
    }

    public static class CollectionsMarshal
    {
        public static Span<T> AsSpan<T>(List<T> list) => list == null ? default : new Span<T>(list._items, 0, list._size);

        public static void SetCount<T>(List<T> list, int count)
        {
            if (count > list.Capacity)
                list.Capacity = count;
            list._size = count;
            list._version++;
        }
    }

    public static class KeyValuePair
    {
        public static KeyValuePair<TKey, TValue> Create<TKey, TValue>(TKey key, TValue value) => new KeyValuePair<TKey, TValue>(key, value);
    }

    public static class Enum
    {
        public static TEnum Parse<TEnum>(string value) where TEnum : struct => (TEnum)global::System.Enum.Parse(typeof(TEnum), value);
        public static TEnum Parse<TEnum>(string value, bool ignoreCase) where TEnum : struct => (TEnum)global::System.Enum.Parse(typeof(TEnum), value, ignoreCase);
        public static bool TryParse<TEnum>(string value, out TEnum result) where TEnum : struct => TryParse(value, false, out result);

        public static bool TryParse<TEnum>(string value, bool ignoreCase, out TEnum result) where TEnum : struct
        {
            bool success = global::System.Enum.TryParse(typeof(TEnum), value, ignoreCase, out object boxed);
            result = success ? (TEnum)boxed : default;
            return success;
        }

        public static string GetName<TEnum>(TEnum value) where TEnum : struct => global::System.Enum.GetName(typeof(TEnum), value);
        public static string[] GetNames<TEnum>() where TEnum : struct => global::System.Enum.GetNames(typeof(TEnum));
        public static bool IsDefined<TEnum>(TEnum value) where TEnum : struct => global::System.Enum.IsDefined(typeof(TEnum), value);

        public static TEnum[] GetValues<TEnum>() where TEnum : struct
        {
            global::System.Array values = global::System.Enum.GetValuesAsUnderlyingType(typeof(TEnum));
            TEnum[] result = new TEnum[values.Length];
            for (int i = 0; i < result.Length; i++)
                result[i] = (TEnum)global::System.Enum.ToObject(typeof(TEnum), values.GetValue(i));
            return result;
        }
    }

    // The interpreter keeps what it uses where it is, so these do not have to pin anything.
    public static unsafe class Unsafe
    {
        public static ref T NullRef<T>() => ref *(T*)null;
        public static bool IsNullRef<T>(ref readonly T source) { fixed (T* p = &source) return p == null; }
        public static bool AreSame<T>(ref readonly T left, ref readonly T right) { fixed (T* p = &left) fixed (T* q = &right) return p == q; }
        public static ref T AsRef<T>(void* source) => ref *(T*)source;
        public static ref T AsRef<T>(scoped ref readonly T source) { fixed (T* p = &source) return ref *p; }
        public static void* AsPointer<T>(ref readonly T value) { fixed (T* p = &value) return p; }
        public static ref TTo As<TFrom, TTo>(ref TFrom source) { fixed (TFrom* p = &source) return ref *(TTo*)p; }
        public static ref T Add<T>(ref T source, int elementOffset) { fixed (T* p = &source) return ref p[elementOffset]; }
        public static ref T Add<T>(ref T source, nint elementOffset) { fixed (T* p = &source) return ref p[elementOffset]; }
        public static int SizeOf<T>() => sizeof(T);
        public static T ReadUnaligned<T>(void* source) => *(T*)source;
        public static T ReadUnaligned<T>(ref readonly byte source) { fixed (byte* p = &source) return *(T*)p; }
        public static void WriteUnaligned<T>(void* destination, T value) => *(T*)destination = value;
        public static void WriteUnaligned<T>(ref byte destination, T value) { fixed (byte* p = &destination) *(T*)p = value; }
    }

    public static class RuntimeHelpers
    {
        // It decides whether to clear memory that is not in use. To do so without a need is fine.
        public static bool IsReferenceOrContainsReferences<T>() => true;
    }

    public static class MemoryMarshal
    {
        public static ref T GetArrayDataReference<T>(T[] array) => ref array.Length == 0 ? ref Unsafe.NullRef<T>() : ref array[0];
    }
}
