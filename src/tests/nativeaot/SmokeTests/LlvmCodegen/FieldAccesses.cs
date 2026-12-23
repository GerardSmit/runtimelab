// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Loads and stores tell LLVM which part of an object they access, two different parts never alias, and loaded
// references tell how many bytes the object has at least. What could go wrong: LLVM reuses a value that a store
// through another view of the same memory changed, moves a load out of a loop that changes the field, or reads a
// field of a null reference or of a too small object ahead of the test that guards it.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

internal static partial class Program
{
    private class FieldBase
    {
        public int Number;
    }

    private sealed class FieldDerived : FieldBase
    {
        public long Extra;
        public int Other;
    }

    private sealed class FieldLink
    {
        public FieldBase Target;
    }

    private sealed class FieldGeneric<T>
    {
        public T Item;
        public int Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreeInts
    {
        public int A, B, C;
    }

    private sealed class Numbers
    {
        public int Integer;
        public ThreeInts First;
        public ThreeInts Second;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct OverlapStruct
    {
        [FieldOffset(0)] public int Integer;
        [FieldOffset(0)] public float Single;
        [FieldOffset(0)] public short Low;
        [FieldOffset(2)] public short High;
    }

    [StructLayout(LayoutKind.Explicit)]
    private sealed class OverlapClass
    {
        [FieldOffset(0)] public int Integer;
        [FieldOffset(0)] public float Single;
        [FieldOffset(2)] public short High;
    }

    [StructLayout(LayoutKind.Explicit)]
    private sealed class PartsOfLong
    {
        [FieldOffset(0)] public long Whole;
        [FieldOffset(0)] public int Low;
        [FieldOffset(2)] public int Middle;
        [FieldOffset(4)] public int High;
        [FieldOffset(8)] public int Next;
        [FieldOffset(6)] public int Across;
    }

    private sealed class TwoShorts
    {
        public short First;
        public short Second;
    }

    // Has the layout of "TwoShorts".
    private sealed class OneInteger
    {
        public int Value;
    }

    private sealed class OverlapHolder
    {
        public OverlapStruct Value;
    }

    private sealed class Ordered
    {
        public volatile int Volatile;
        public int Counter;
    }

    private static int s_fieldNumber;
    private static object s_fieldReference;
    private static ThreeInts s_fieldStruct;
    [ThreadStatic] private static int t_fieldNumber;
    [ThreadStatic] private static object t_fieldReference;
    private static int s_fieldEffects;

    private static void FieldAccesses()
    {
        SameObject();
        ReinterpretedFields();
        OverlappingFields();
        StructFields();
        StaticFields();
        FieldsInLoops();
        GuardedDerivedFields();
        OrderedFields();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreThenLoad(FieldBase store, FieldBase load, int value)
    {
        int before = load.Number;
        store.Number = value;
        return (before * 1000) + load.Number;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreDerivedLoadBase(FieldDerived store, FieldBase load, int value)
    {
        int before = load.Number;
        store.Number = value;
        return (before * 1000) + load.Number;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreBaseLoadDerived(FieldBase store, FieldDerived load, int value)
    {
        int before = load.Number;
        store.Number = value;
        return (before * 1000) + load.Number;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadCount<T>(FieldGeneric<T> node) => node.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteCount<T>(FieldGeneric<T> node, int value) => node.Count = value;

    // For a reference type "T", this code is shared between the instantiations.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SharedCode<T>(FieldGeneric<T> store, FieldGeneric<T> load, int value, T item)
    {
        int before = ReadCount(load);
        WriteCount(store, value);
        int after = load.Count;
        store.Item = item;
        return (before * 1000) + after + (ReferenceEquals(load.Item, item) ? 0 : -1000000);
    }

    private static void SameObject()
    {
        var node = new FieldDerived { Number = 1 };
        int result = StoreThenLoad(node, node, 2);
        Check(result == 1002, $"store and load through two references: {result}");

        result = StoreDerivedLoadBase(node, node, 3);
        Check(result == 2003, $"store through the derived class, load through the base class: {result}");

        result = StoreBaseLoadDerived(node, node, 4);
        Check(result == 3004, $"store through the base class, load through the derived class: {result}");

        var generic = new FieldGeneric<string> { Count = 1 };
        result = SharedCode(generic, generic, 5, Opaque("item"));
        Check(result == 1005, $"field of a generic class in shared code: {result}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreThroughRef(Numbers numbers, ref int field, int value)
    {
        int before = numbers.Integer;
        field = value;
        return (before * 1000) + numbers.Integer;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoadThroughRef(Numbers numbers, ref int field, int value)
    {
        int before = field;
        numbers.Integer = value;
        return (before * 1000) + field;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreAsSingle(Numbers numbers, float value)
    {
        int before = numbers.Integer;
        Unsafe.As<int, float>(ref numbers.Integer) = value;
        return numbers.Integer - before;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint StoreAsUnsigned(Numbers numbers, uint value)
    {
        numbers.Integer = 1;
        Unsafe.As<int, uint>(ref numbers.Integer) = value;
        return (uint)numbers.Integer;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreNextField(Numbers numbers, int value)
    {
        int before = numbers.First.B;
        Unsafe.Add(ref numbers.First.A, 1) = value;
        return (before * 1000) + numbers.First.B;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreTwoFields(Numbers numbers, long value)
    {
        int before = numbers.First.B;
        Unsafe.As<int, long>(ref numbers.First.A) = value;
        return (before * 1000) + numbers.First.B;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreBytes(Numbers numbers, byte value)
    {
        int before = numbers.First.B;
        Span<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref numbers.First, 1));
        bytes.Slice(sizeof(int), sizeof(int)).Fill(value);
        return numbers.First.B - before;
    }

    private static void ReinterpretedFields()
    {
        var numbers = new Numbers { Integer = 1 };
        int result = StoreThroughRef(numbers, ref numbers.Integer, 2);
        Check(result == 1002, $"store through a reference to the field: {result}");

        result = LoadThroughRef(numbers, ref numbers.Integer, 3);
        Check(result == 2003, $"load through a reference to the field: {result}");

        result = StoreAsSingle(numbers, 1.0f);
        Check(result == 0x3F800000 - 3, $"store of a float to an int field: {result}");

        uint unsigned = StoreAsUnsigned(numbers, 0xF0000001);
        Check(unsigned == 0xF0000001, $"store of a uint to an int field: {unsigned}");

        numbers.First.B = 4;
        result = StoreNextField(numbers, 5);
        Check(result == 4005, $"store to the next field of a struct: {result}");

        result = StoreTwoFields(numbers, 6L << 32);
        Check(result == 5006, $"store that covers two fields: {result}");

        result = StoreBytes(numbers, 1);
        Check(result == 0x01010101 - 6, $"store of bytes over a struct field: {result}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OverlapInField(OverlapHolder holder)
    {
        holder.Value.Integer = 1;
        holder.Value.Single = 2.0f;
        int first = holder.Value.Integer;
        holder.Value.High = 1;
        int second = holder.Value.Integer;
        holder.Value.Integer = 0x00050006;
        // The upper half of 2.0f is 0x4000, which the store of 1 replaces.
        return (first == 0x40000000) && (second == 0x00010000)
            ? (holder.Value.Low * 1000) + holder.Value.High
            : -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OverlapInClass(OverlapClass value)
    {
        value.Integer = 1;
        value.Single = 2.0f;
        int first = value.Integer;
        value.High = 0x1234;
        return value.Integer - first;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool OverlappingParts(PartsOfLong store, PartsOfLong load)
    {
        store.Whole = 0x0807060504030201;
        bool halves = (load.Low == 0x04030201) && (load.High == 0x08070605) && (load.Middle == 0x06050403);
        store.Middle = 0x16151413;
        bool middle = (load.Low == 0x14130201) && (load.High == 0x08071615) && (load.Whole == 0x0807161514130201);
        store.Next = 0x0C0B0A09;
        store.Across = 0x1A191817;
        bool across = (load.High == 0x18171615) && (load.Next == 0x0C0B1A19) && (load.Whole == 0x1817161514130201);
        store.High = 0;
        return halves && middle && across && (load.Whole == 0x14130201) && ((load.Across >> 16) == 0x1A19);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreThroughMirror(TwoShorts target, int value)
    {
        Unsafe.As<OneInteger>(target).Value = value;
        return (target.First * 1000) + target.Second;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoadThroughMirror(TwoShorts target, short first, short second)
    {
        target.First = first;
        target.Second = second;
        return Unsafe.As<OneInteger>(target).Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OverlapInElement(OverlapStruct[] values, int store, int load)
    {
        int before = values[load].Integer;
        values[store].Single = 1.0f;
        return values[load].Integer - before;
    }

    private static void OverlappingFields()
    {
        var holder = new OverlapHolder();
        int result = OverlapInField(holder);
        Check(result == 6005, $"overlapping fields of a struct in a class: {result}");

        // The upper half of 2.0f is 0x4000.
        result = OverlapInClass(new OverlapClass());
        Check(result == (0x1234 - 0x4000) << 16, $"overlapping fields of a class: {result}");

        var parts = new PartsOfLong();
        Check(OverlappingParts(parts, parts), "fields of a class that share some of their bytes");

        var shorts = new TwoShorts();
        result = StoreThroughMirror(shorts, Opaque(0x00030002));
        Check(result == 2003, $"store through a class with the same layout: {result}");
        result = LoadThroughMirror(shorts, 4, 5);
        Check(result == 0x00050004, $"load through a class with the same layout: {result:X}");

        result = OverlapInElement(new OverlapStruct[2], Opaque(1), Opaque(1));
        Check(result == 0x3F800000, $"overlapping fields of an array element: {result}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CopyThenLoad(Numbers numbers)
    {
        int before = numbers.Second.B;
        numbers.Second = numbers.First;
        return (before * 1000) + numbers.Second.B;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StoreThenCopy(Numbers numbers, int value)
    {
        numbers.First.B = value;
        ThreeInts copy = numbers.First;
        numbers.First.B = value + 1;
        return (copy.B * 1000) + numbers.First.B;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ElementField(ThreeInts[] elements, int store, int load, int value)
    {
        int before = elements[load].B;
        elements[store].B = value;
        return (before * 1000) + elements[load].B;
    }

    private static void StructFields()
    {
        var numbers = new Numbers();
        numbers.First.B = 2;
        numbers.Second.B = 1;
        int result = CopyThenLoad(numbers);
        Check(result == 1002, $"copy of a struct field, then a load: {result}");

        result = StoreThenCopy(numbers, 3);
        Check(result == 3004, $"store to a struct field, then a copy: {result}");

        var elements = new ThreeInts[3];
        elements[2].B = 5;
        result = ElementField(elements, Opaque(2), Opaque(2), 6);
        Check(result == 5006, $"field of an array element through two indexes: {result}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StaticNumber(ref int alias, int value)
    {
        int before = s_fieldNumber;
        alias = value;
        return (before * 1000) + s_fieldNumber;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool StaticReference(ref object alias, object value)
    {
        object before = s_fieldReference;
        alias = value;
        return (before != value) && (s_fieldReference == value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StaticStruct(ref ThreeInts alias, int value)
    {
        int before = s_fieldStruct.B;
        alias.B = value;
        int middle = s_fieldStruct.B;
        s_fieldStruct = default;
        return (before * 1000000) + (middle * 1000) + alias.B;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ThreadStaticNumber(ref int alias, int value)
    {
        int before = t_fieldNumber;
        alias = value;
        return (before * 1000) + t_fieldNumber;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ThreadStaticReference(ref object alias, object value)
    {
        object before = t_fieldReference;
        alias = value;
        return (before != value) && (t_fieldReference == value);
    }

    private static void StaticFields()
    {
        s_fieldNumber = 1;
        int result = StaticNumber(ref s_fieldNumber, 2);
        Check(result == 1002, $"static int: {result}");
        Check(StaticReference(ref s_fieldReference, new object()), "static reference");

        s_fieldStruct.B = 3;
        result = StaticStruct(ref s_fieldStruct, 4);
        Check(result == 3004000, $"static struct: {result}");

        t_fieldNumber = 5;
        result = ThreadStaticNumber(ref t_fieldNumber, 6);
        Check(result == 5006, $"thread static int: {result}");
        Check(ThreadStaticReference(ref t_fieldReference, new object()), "thread static reference");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Increment(FieldBase target) => target.Number++;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoopWithStore(FieldBase load, FieldBase store, int count)
    {
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += load.Number;
            store.Number++;
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoopWithCall(FieldBase load, FieldBase store, int count)
    {
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += load.Number;
            Increment(store);
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoopWithoutStore(FieldBase load, int count)
    {
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += load.Number;
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoopWithCondition(FieldLink link, bool read, int count)
    {
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum++;
            if (read)
            {
                sum += link.Target.Number;
            }
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoopOverObjects(FieldBase[] objects)
    {
        int sum = 0;
        for (int i = 0; i < objects.Length; i++)
        {
            s_fieldEffects++;
            sum += objects[i].Number;
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoopClearingTheReference(FieldLink link, int count)
    {
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            s_fieldEffects++;
            sum += link.Target.Number;
            if (i == 1)
            {
                link.Target = null;
            }
        }

        return sum;
    }

    private static bool ThrowsNullReference(Func<int> action)
    {
        try
        {
            action();
            return false;
        }
        catch (NullReferenceException)
        {
            return true;
        }
    }

    private static void FieldsInLoops()
    {
        var node = new FieldBase { Number = 1 };
        int result = LoopWithStore(node, node, 4);
        Check(result == 1 + 2 + 3 + 4, $"loop which stores to the field through another reference: {result}");

        node.Number = 1;
        result = LoopWithStore(node, new FieldBase(), 4);
        Check(result == 4, $"loop which stores to the field of another object: {result}");

        result = LoopWithCall(node, node, 4);
        Check(result == 1 + 2 + 3 + 4, $"loop which changes the field in a call: {result}");

        node.Number = 3;
        result = LoopWithoutStore(node, 4);
        Check(result == 12, $"loop which does not change the field: {result}");

        result = LoopWithoutStore(Opaque<FieldBase>(null), Opaque(0));
        Check(result == 0, $"loop with no iterations over a null object: {result}");

        result = LoopWithCondition(Opaque(new FieldLink()), Opaque(false), 4);
        Check(result == 4, $"null object behind a condition that is false: {result}");
        result = LoopWithCondition(Opaque<FieldLink>(null), Opaque(false), 4);
        Check(result == 4, $"null holder behind a condition that is false: {result}");
        result = LoopWithCondition(Opaque<FieldLink>(null), Opaque(true), Opaque(0));
        Check(result == 0, $"null holder in a loop with no iterations: {result}");

        s_fieldEffects = 0;
        FieldBase[] objects = { new FieldBase(), new FieldBase(), null, new FieldBase() };
        Check(ThrowsNullReference(() => LoopOverObjects(objects)), "null object in the third iteration");
        Check(s_fieldEffects == 3, $"side effects before the exception: {s_fieldEffects}");

        s_fieldEffects = 0;
        var link = new FieldLink { Target = node };
        Check(ThrowsNullReference(() => LoopClearingTheReference(link, 4)), "reference cleared by the loop");
        Check(s_fieldEffects == 3, $"side effects before the exception of the cleared reference: {s_fieldEffects}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SumDerivedFields(FieldLink link, int count)
    {
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            if (link.Target is FieldDerived derived)
            {
                sum += derived.Extra + derived.Other;
            }

            sum += link.Target.Number;
        }

        return sum;
    }

    private static void GuardedDerivedFields()
    {
        var link = new FieldLink { Target = new FieldBase { Number = 1 } };
        long sum = SumDerivedFields(link, 5);
        Check(sum == 5, $"object of the base class behind a type test: {sum}");

        link.Target = new FieldDerived { Number = 1, Extra = 1L << 32, Other = 2 };
        sum = SumDerivedFields(link, 5);
        Check(sum == 5 * ((1L << 32) + 3), $"object of the derived class behind a type test: {sum}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int VolatileField(Ordered first, Ordered second)
    {
        int before = first.Volatile;
        second.Volatile = before + 1;
        return (before * 1000) + first.Volatile;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int InterlockedField(Ordered ordered)
    {
        int before = ordered.Counter;
        Interlocked.Increment(ref ordered.Counter);
        int incremented = ordered.Counter;
        Volatile.Write(ref ordered.Counter, incremented + 1);
        int written = ordered.Counter;
        ordered.Counter = written + 1;
        return (before * 1000000) + (incremented * 10000) + (written * 100) + Volatile.Read(ref ordered.Counter);
    }

    // A new object is initialized, published in a field of another object, and read back through it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Publish(FieldLink link, int number)
    {
        link.Target = new FieldDerived { Number = number, Extra = number * 2L, Other = number * 3 };
        var published = (FieldDerived)link.Target;
        return published.Number + published.Extra + published.Other;
    }

    private static void OrderedFields()
    {
        var ordered = new Ordered { Volatile = 1, Counter = 1 };
        int result = VolatileField(ordered, ordered);
        Check(result == 1002, $"volatile field: {result}");

        result = InterlockedField(ordered);
        Check(result == 1020304, $"field with interlocked and volatile accesses: {result}");

        var link = new FieldLink();
        long published = Publish(link, 7);
        Check(published == 42, $"fields of a published object: {published}");
        GC.Collect();
        Check((link.Target.Number == 7) && (((FieldDerived)link.Target).Extra == 14), "published object after a GC");
    }
}
