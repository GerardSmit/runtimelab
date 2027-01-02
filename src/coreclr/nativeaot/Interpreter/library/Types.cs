// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

#pragma warning disable CA1066, CA1067

namespace System
{
    /// <summary>The interpreter boxes and unboxes this like the real one, so the fields have to stay as they are.</summary>
    public struct Nullable<T> where T : struct
    {
        private readonly bool hasValue;
        internal T value;

        public Nullable(T value) { this.value = value; hasValue = true; }
        public readonly bool HasValue => hasValue;
        public readonly T Value => hasValue ? value : throw new InvalidOperationException("Nullable object must have a value.");
        public readonly T GetValueOrDefault() => value;
        public readonly T GetValueOrDefault(T defaultValue) => hasValue ? value : defaultValue;
        public override bool Equals(object other) => hasValue ? other != null && value.Equals(other) : other == null;
        public override int GetHashCode() => hasValue ? value.GetHashCode() : 0;
        public override string ToString() => hasValue ? value.ToString() : "";
        public static implicit operator Nullable<T>(T value) => new Nullable<T>(value);
        public static explicit operator T(Nullable<T> value) => value.Value;
    }

    public struct ValueTuple<T1> : IEquatable<ValueTuple<T1>>
    {
        public T1 Item1;
        public ValueTuple(T1 item1) => Item1 = item1;
        public bool Equals(ValueTuple<T1> other) => EqualityComparer<T1>.Default.Equals(Item1, other.Item1);
        public override bool Equals(object obj) => obj is ValueTuple<T1> other && Equals(other);
        public override int GetHashCode() => EqualityComparer<T1>.Default.GetHashCode(Item1);
        public override string ToString() => $"({Item1})";
    }

    public struct ValueTuple<T1, T2> : IEquatable<ValueTuple<T1, T2>>
    {
        public T1 Item1;
        public T2 Item2;
        public ValueTuple(T1 item1, T2 item2) { Item1 = item1; Item2 = item2; }
        public bool Equals(ValueTuple<T1, T2> other) => EqualityComparer<T1>.Default.Equals(Item1, other.Item1) && EqualityComparer<T2>.Default.Equals(Item2, other.Item2);
        public override bool Equals(object obj) => obj is ValueTuple<T1, T2> other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(EqualityComparer<T1>.Default.GetHashCode(Item1), EqualityComparer<T2>.Default.GetHashCode(Item2));
        public override string ToString() => $"({Item1}, {Item2})";
    }

    public struct ValueTuple<T1, T2, T3> : IEquatable<ValueTuple<T1, T2, T3>>
    {
        public T1 Item1;
        public T2 Item2;
        public T3 Item3;
        public ValueTuple(T1 item1, T2 item2, T3 item3) { Item1 = item1; Item2 = item2; Item3 = item3; }
        public bool Equals(ValueTuple<T1, T2, T3> other) => EqualityComparer<T1>.Default.Equals(Item1, other.Item1) && EqualityComparer<T2>.Default.Equals(Item2, other.Item2) && EqualityComparer<T3>.Default.Equals(Item3, other.Item3);
        public override bool Equals(object obj) => obj is ValueTuple<T1, T2, T3> other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(EqualityComparer<T1>.Default.GetHashCode(Item1), EqualityComparer<T2>.Default.GetHashCode(Item2), EqualityComparer<T3>.Default.GetHashCode(Item3));
        public override string ToString() => $"({Item1}, {Item2}, {Item3})";
    }

    public struct ValueTuple<T1, T2, T3, T4> : IEquatable<ValueTuple<T1, T2, T3, T4>>
    {
        public T1 Item1;
        public T2 Item2;
        public T3 Item3;
        public T4 Item4;
        public ValueTuple(T1 item1, T2 item2, T3 item3, T4 item4) { Item1 = item1; Item2 = item2; Item3 = item3; Item4 = item4; }
        public bool Equals(ValueTuple<T1, T2, T3, T4> other) => EqualityComparer<T1>.Default.Equals(Item1, other.Item1) && EqualityComparer<T2>.Default.Equals(Item2, other.Item2) && EqualityComparer<T3>.Default.Equals(Item3, other.Item3) && EqualityComparer<T4>.Default.Equals(Item4, other.Item4);
        public override bool Equals(object obj) => obj is ValueTuple<T1, T2, T3, T4> other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(EqualityComparer<T1>.Default.GetHashCode(Item1), EqualityComparer<T2>.Default.GetHashCode(Item2), EqualityComparer<T3>.Default.GetHashCode(Item3), EqualityComparer<T4>.Default.GetHashCode(Item4));
        public override string ToString() => $"({Item1}, {Item2}, {Item3}, {Item4})";
    }

    public readonly ref struct Span<T>
    {
        internal readonly ref T _reference;
        private readonly int _length;

        public Span(T[] array) { if (array != null) { _reference = ref MemoryMarshal.GetArrayDataReference(array); _length = array.Length; } }

        public Span(T[] array, int start, int length)
        {
            if ((uint)start > (uint)(array?.Length ?? 0) || (uint)length > (uint)((array?.Length ?? 0) - start))
                throw new ArgumentOutOfRangeException();
            if (array != null)
                _reference = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(array), start);
            _length = length;
        }

        public unsafe Span(void* pointer, int length) { _reference = ref Unsafe.AsRef<T>(pointer); _length = length; }
        public Span(ref T reference) { _reference = ref reference; _length = 1; }
        internal Span(ref T reference, int length) { _reference = ref reference; _length = length; }

        public ref T this[int index] { get { if ((uint)index >= (uint)_length) throw new IndexOutOfRangeException(); return ref Unsafe.Add(ref _reference, index); } }
        public int Length => _length;
        public bool IsEmpty => _length == 0;
        public static Span<T> Empty => default;
        public static implicit operator Span<T>(T[] array) => new Span<T>(array);
        public static implicit operator ReadOnlySpan<T>(Span<T> span) => new ReadOnlySpan<T>(ref span._reference, span._length);
        public Span<T> Slice(int start) => Slice(start, _length - start);
        public Span<T> Slice(int start, int length) => (uint)start > (uint)_length || (uint)length > (uint)(_length - start) ? throw new ArgumentOutOfRangeException() : new Span<T>(ref Unsafe.Add(ref _reference, start), length);
        public void Clear() => Fill(default);
        public void Fill(T value) { for (int i = 0; i < _length; i++) this[i] = value; }
        public void CopyTo(Span<T> destination) => ((ReadOnlySpan<T>)this).CopyTo(destination);
        public T[] ToArray() => ((ReadOnlySpan<T>)this).ToArray();
        public Enumerator GetEnumerator() => new Enumerator { _span = this, _index = -1 };

        public ref struct Enumerator
        {
            internal Span<T> _span;
            internal int _index;
            public bool MoveNext() => ++_index < _span.Length;
            public readonly ref T Current => ref _span[_index];
        }
    }

    public readonly ref struct ReadOnlySpan<T>
    {
        internal readonly ref T _reference;
        private readonly int _length;

        public ReadOnlySpan(T[] array) { Span<T> span = new Span<T>(array); _reference = ref span._reference; _length = span.Length; }
        public ReadOnlySpan(T[] array, int start, int length) { Span<T> span = new Span<T>(array, start, length); _reference = ref span._reference; _length = length; }
        public unsafe ReadOnlySpan(void* pointer, int length) { _reference = ref Unsafe.AsRef<T>(pointer); _length = length; }
        public ReadOnlySpan(ref readonly T reference) { _reference = ref Unsafe.AsRef(in reference); _length = 1; }
        internal ReadOnlySpan(ref T reference, int length) { _reference = ref reference; _length = length; }

        public ref readonly T this[int index] { get { if ((uint)index >= (uint)_length) throw new IndexOutOfRangeException(); return ref Unsafe.Add(ref _reference, index); } }
        public int Length => _length;
        public bool IsEmpty => _length == 0;
        public static ReadOnlySpan<T> Empty => default;
        public static implicit operator ReadOnlySpan<T>(T[] array) => new ReadOnlySpan<T>(array);
        public ReadOnlySpan<T> Slice(int start) => Slice(start, _length - start);
        public ReadOnlySpan<T> Slice(int start, int length) => (uint)start > (uint)_length || (uint)length > (uint)(_length - start) ? throw new ArgumentOutOfRangeException() : new ReadOnlySpan<T>(ref Unsafe.Add(ref _reference, start), length);

        public void CopyTo(Span<T> destination)
        {
            if (_length > destination.Length)
                throw new ArgumentException("Destination is too short.");
            if (Unsafe.IsAddressLessThan(ref _reference, ref destination._reference))
                for (int i = _length - 1; i >= 0; i--)
                    destination[i] = this[i];
            else
                for (int i = 0; i < _length; i++)
                    destination[i] = this[i];
        }

        public T[] ToArray()
        {
            T[] array = new T[_length];
            for (int i = 0; i < array.Length; i++)
                array[i] = this[i];
            return array;
        }

        public Enumerator GetEnumerator() => new Enumerator { _span = this, _index = -1 };

        public ref struct Enumerator
        {
            internal ReadOnlySpan<T> _span;
            internal int _index;
            public bool MoveNext() => ++_index < _span.Length;
            public readonly ref readonly T Current => ref _span[_index];
        }
    }
}

namespace System.Collections.Generic
{
    public readonly struct KeyValuePair<TKey, TValue>
    {
        private readonly TKey key;
        private readonly TValue value;
        public KeyValuePair(TKey key, TValue value) { this.key = key; this.value = value; }
        public TKey Key => key;
        public TValue Value => value;
        public override string ToString() => $"[{key}, {value}]";
        public void Deconstruct(out TKey key, out TValue value) { key = Key; value = Value; }
    }
}

namespace System.Collections.ObjectModel
{
    public class ReadOnlyCollection<T> : IList<T>, IReadOnlyList<T>
    {
        private readonly IList<T> list;
        public ReadOnlyCollection(IList<T> list) => this.list = list ?? throw new ArgumentNullException(nameof(list));
        protected IList<T> Items => list;
        public int Count => list.Count;
        public T this[int index] => list[index];
        public bool Contains(T value) => list.Contains(value);
        public void CopyTo(T[] array, int index) => list.CopyTo(array, index);
        public int IndexOf(T value) => list.IndexOf(value);
        public IEnumerator<T> GetEnumerator() => list.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => list.GetEnumerator();
        bool ICollection<T>.IsReadOnly => true;
        T IList<T>.this[int index] { get => list[index]; set => throw new NotSupportedException(); }
        void ICollection<T>.Add(T value) => throw new NotSupportedException();
        void ICollection<T>.Clear() => throw new NotSupportedException();
        void IList<T>.Insert(int index, T value) => throw new NotSupportedException();
        bool ICollection<T>.Remove(T value) => throw new NotSupportedException();
        void IList<T>.RemoveAt(int index) => throw new NotSupportedException();
    }
}

namespace NativeAot.Interpreter
{
    /// <summary>
    /// The generic interfaces of an array of structs of a loaded assembly. The interpreter puts it around the array for
    /// a call through one of them.
    /// </summary>
    internal sealed class ArrayInterfaces<T> : IList<T>, IReadOnlyList<T>
    {
        private readonly T[] _array;
        public ArrayInterfaces(T[] array) => _array = array;
        public int Count => _array.Length;
        public bool IsReadOnly => true;
        public T this[int index] { get => _array[index]; set => _array[index] = value; }
        public bool Contains(T value) => IndexOf(value) >= 0;
        public int IndexOf(T value) => Methods.Array.IndexOf(_array, value);
        public void CopyTo(T[] array, int index) => global::System.Array.Copy(_array, 0, array, index, _array.Length);
        public IEnumerator<T> GetEnumerator() => new Enumerator { _array = _array };
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void Add(T value) => throw new NotSupportedException("Collection was of a fixed size.");
        public void Clear() => throw new NotSupportedException("Collection was of a fixed size.");
        public void Insert(int index, T value) => throw new NotSupportedException("Collection was of a fixed size.");
        public bool Remove(T value) => throw new NotSupportedException("Collection was of a fixed size.");
        public void RemoveAt(int index) => throw new NotSupportedException("Collection was of a fixed size.");

        private sealed class Enumerator : IEnumerator<T>
        {
            internal T[] _array;
            private int _index = -1;
            public T Current => _array[_index];
            object IEnumerator.Current => Current;
            public bool MoveNext() => ++_index < _array.Length;
            public void Reset() => _index = -1;
            public void Dispose() { }
        }
    }
}
