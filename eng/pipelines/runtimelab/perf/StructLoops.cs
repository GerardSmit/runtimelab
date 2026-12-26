// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Loops that call the methods of a local struct: enumerators as apps write them, builders and math types. They are only
// fast if the compiler inlines those methods, so none of them has AggressiveInlining. Class.Enumerator is for comparison.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

public static unsafe partial class Bench
{
    private static HashSet<int> s_intSet;
    private static Queue<int> s_queue;
    private static ListNode s_listNodes;

    private static void RegisterStructLoops()
    {
        s_intSet = new HashSet<int>(s_intDict.Keys);
        s_queue = new Queue<int>(s_ints);
        for (int i = s_ints.Length - 1; i >= 0; i--) s_listNodes = new ListNode { Value = s_ints[i], Next = s_listNodes };

        Add("Struct.ArrayEnumerator", StructArrayEnumerator);
        Add("Struct.SpanEnumerator", StructSpanEnumerator);
        Add("Struct.NodeEnumerator", StructNodeEnumerator);
        Add("Struct.FilterEnumerator", StructFilterEnumerator);
        Add("Struct.SixFieldEnumerator", StructSixFieldEnumerator);
        Add("Struct.StateMachine", StructStateMachine);
        Add("Struct.GenericEnumerator", StructGenericEnumerator);
        Add("Struct.WrappedEnumerator", StructWrappedEnumerator);
        Add("Struct.VectorMath", StructVectorMath);
        Add("Struct.Builder", StructBuilder);
        Add("Class.Enumerator", ClassEnumerator);
        Add("Dictionary.Foreach", DictionaryForeach);
        Add("HashSet.Foreach", HashSetForeach);
        Add("Queue.Foreach", QueueForeach);
    }

    private sealed class ListNode
    {
        public int Value;
        public ListNode Next;
    }

    private struct ArrayEnumerator : IEnumerator<int>
    {
        private readonly int[] _array;
        private int _index;

        public ArrayEnumerator(int[] array) { _array = array; _index = -1; }
        public ArrayEnumerator GetEnumerator() => this;
        public int Current => _array[_index];
        object IEnumerator.Current => Current;
        public void Reset() => _index = -1;
        public void Dispose() { }

        public bool MoveNext()
        {
            int index = _index + 1;
            if (index >= _array.Length) return false;
            _index = index;
            return true;
        }
    }

    private ref struct SpanEnumerator
    {
        private readonly ReadOnlySpan<int> _span;
        private int _index;

        public SpanEnumerator(ReadOnlySpan<int> span) { _span = span; _index = -1; }
        public SpanEnumerator GetEnumerator() => this;
        public int Current => _span[_index];

        public bool MoveNext()
        {
            int index = _index + 1;
            if (index >= _span.Length) return false;
            _index = index;
            return true;
        }
    }

    private struct NodeEnumerator
    {
        private ListNode _next;
        private int _current;

        public NodeEnumerator(ListNode node) { _next = node; _current = 0; }
        public NodeEnumerator GetEnumerator() => this;
        public int Current => _current;

        public bool MoveNext()
        {
            ListNode node = _next;
            if (node == null) return false;
            _current = node.Value;
            _next = node.Next;
            return true;
        }
    }

    private struct FilterEnumerator
    {
        private readonly int[] _array;
        private readonly int _mask;
        private int _index;
        private int _current;

        public FilterEnumerator(int[] array, int mask) { _array = array; _mask = mask; _index = 0; _current = 0; }
        public FilterEnumerator GetEnumerator() => this;
        public int Current => _current;

        public bool MoveNext()
        {
            while ((uint)_index < (uint)_array.Length)
            {
                int value = _array[_index++];
                if ((value & _mask) != 0)
                {
                    _current = value;
                    return true;
                }
            }
            return false;
        }
    }

    private struct SixFieldEnumerator
    {
        private readonly int[] _array;
        private readonly int _end;
        private readonly int _step;
        private int _index;
        private int _count;
        private int _current;

        public SixFieldEnumerator(int[] array) { _array = array; _end = array.Length; _step = 1; _index = 0; _count = 0; _current = 0; }
        public SixFieldEnumerator GetEnumerator() => this;
        public int Current => _current;

        public bool MoveNext()
        {
            if (_index >= _end)
            {
                _current = 0;
                return false;
            }
            if (_array == null) throw new InvalidOperationException();
            _current = _array[_index];
            _index += _step;
            _count++;
            return true;
        }
    }

    // What the C# compiler makes of an iterator with "yield return" in a loop, but as a struct.
    private struct StateMachine
    {
        private readonly int[] _array;
        private int _state;
        private int _index;
        private int _current;

        public StateMachine(int[] array) { _array = array; _state = 0; _index = 0; _current = 0; }
        public StateMachine GetEnumerator() => this;
        public int Current => _current;

        public bool MoveNext()
        {
            switch (_state)
            {
                case 0:
                    _index = 0;
                    _state = 1;
                    goto case 1;
                case 1:
                    if (_index < _array.Length)
                    {
                        _current = _array[_index];
                        _state = 2;
                        return true;
                    }
                    _state = 3;
                    return false;
                case 2:
                    _index++;
                    _state = 1;
                    goto case 1;
                default:
                    return false;
            }
        }
    }

    private struct WrappedEnumerator<TEnumerator> where TEnumerator : struct, IEnumerator<int>
    {
        private TEnumerator _inner;
        private int _current;

        public WrappedEnumerator(TEnumerator inner) { _inner = inner; _current = 0; }
        public WrappedEnumerator<TEnumerator> GetEnumerator() => this;
        public int Current => _current;

        public bool MoveNext()
        {
            while (_inner.MoveNext())
            {
                int value = _inner.Current;
                if (value != 7)
                {
                    _current = value * 2;
                    return true;
                }
            }
            return false;
        }
    }

    private sealed class ObjectEnumerator
    {
        private readonly int[] _array;
        private int _index = -1;

        public ObjectEnumerator(int[] array) => _array = array;
        public ObjectEnumerator GetEnumerator() => this;
        public int Current => _array[_index];

        public bool MoveNext()
        {
            int index = _index + 1;
            if (index >= _array.Length) return false;
            _index = index;
            return true;
        }
    }

    private readonly struct Vec3
    {
        private readonly float _x, _y, _z;

        public Vec3(float x, float y, float z) { _x = x; _y = y; _z = z; }
        public float Sum => _x + _y + _z;
        public static Vec3 Add(in Vec3 a, in Vec3 b) => new Vec3(a._x + b._x, a._y + b._y, a._z + b._z);
        public static Vec3 Scale(in Vec3 a, float s) => new Vec3(a._x * s, a._y * s, a._z * s);
        public static float Dot(in Vec3 a, in Vec3 b) => a._x * b._x + a._y * b._y + a._z * b._z;

        public Vec3 Reflect(in Vec3 normal)
        {
            float d = 2 * Dot(this, normal);
            return new Vec3(_x - d * normal._x, _y - d * normal._y, _z - d * normal._z);
        }
    }

    private struct HashBuilder
    {
        private long _hash;
        private int _count;
        private int _last;

        public readonly long Value => _hash + _count + _last;

        public void Add(int value)
        {
            _hash = (_hash ^ value) * 1099511628211L;
            _last = value;
            if ((++_count & 7) == 0) _hash ^= _hash >> 32;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructArrayEnumerator(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in new ArrayEnumerator(s_ints)) sum += v;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructSpanEnumerator(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in new SpanEnumerator(s_ints)) sum += v;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructNodeEnumerator(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in new NodeEnumerator(s_listNodes)) sum += v;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructFilterEnumerator(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in new FilterEnumerator(s_ints, 6)) sum += v;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructSixFieldEnumerator(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in new SixFieldEnumerator(s_ints)) sum += v;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructStateMachine(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in new StateMachine(s_ints)) sum += v;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumOf<TEnumerator>(TEnumerator enumerator) where TEnumerator : struct, IEnumerator<int>
    {
        int sum = 0;
        while (enumerator.MoveNext()) sum += enumerator.Current;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructGenericEnumerator(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += SumOf(new ArrayEnumerator(s_ints));
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructWrappedEnumerator(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in new WrappedEnumerator<ArrayEnumerator>(new ArrayEnumerator(s_ints))) sum += v;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructVectorMath(int n)
    {
        Vec3 position = new Vec3(1, 2, 3);
        Vec3 velocity = new Vec3(0.1f, 0.2f, 0.3f);
        Vec3 normal = new Vec3(0, 1, 0);
        for (int k = 0; k < n; k++)
        {
            position = Vec3.Add(position, Vec3.Scale(velocity, 0.01f));
            if (Vec3.Dot(position, normal) > 5) velocity = velocity.Reflect(normal);
        }
        return (long)(position.Sum * 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructBuilder(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            HashBuilder builder = default;
            for (int i = 0; i < s_ints.Length; i++) builder.Add(s_ints[i]);
            total += builder.Value;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ClassEnumerator(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in new ObjectEnumerator(s_ints)) sum += v;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long DictionaryForeach(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (KeyValuePair<int, int> pair in s_intDict) sum += pair.Value;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long HashSetForeach(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in s_intSet) sum += v;
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long QueueForeach(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in s_queue) sum += v;
            total += sum;
        }
        return total;
    }
}
