// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The null check of a pointer plus an offset tests only the pointer, where it is certain which of the two is the
// pointer. What could go wrong: an access through a null pointer is not turned into a NullReferenceException, the
// exception comes after a side effect that follows the access, a valid pointer with a negative offset or an index is
// taken for a null pointer, or so is the zero in a sum whose other part is the pointer.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static unsafe partial class Program
{
    private struct PointerElement
    {
        public long First;
        public int Second;
    }

    private static int s_pointerEffects;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadByte(byte* p, int index)
    {
        long value = p[index];
        s_pointerEffects++;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadChar(char* p, int index)
    {
        long value = p[index + 1];
        s_pointerEffects++;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadInt(int* p, int index)
    {
        long value = p[index];
        s_pointerEffects++;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadLong(long* p, int index)
    {
        long value = p[index];
        s_pointerEffects++;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadElement(PointerElement* p, int index)
    {
        long value = p[index].Second;
        s_pointerEffects++;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteByte(byte* p, int index)
    {
        p[index] = 1;
        s_pointerEffects++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteInt(int* p, int index)
    {
        p[index] = 1;
        s_pointerEffects++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteLong(long* p, int index)
    {
        p[index] = 1;
        s_pointerEffects++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteElement(PointerElement* p, int index)
    {
        p[index] = new PointerElement { First = 1, Second = 2 };
        s_pointerEffects++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadConstantIndexes(int* p, int which)
    {
        long value = which switch
        {
            0 => p[0],
            1 => p[3],
            _ => p[-3]
        };
        s_pointerEffects++;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteConstantIndexes(long* p, int which)
    {
        if (which == 0)
        {
            p[2] = 1;
        }
        else
        {
            p[-2] = 1;
        }

        s_pointerEffects++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SumForward(int* p, int count)
    {
        long sum = 0;
        for (int i = 0; i < count; i++)
        {
            sum += p[i];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SumBackward(int* end, int count)
    {
        long sum = 0;
        for (int i = 1; i <= count; i++)
        {
            sum += end[-i];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillInLoop(PointerElement* p, int first, int count)
    {
        for (int i = first; i < first + count; i++)
        {
            s_pointerEffects++;
            p[i].Second = i;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SumFromStart(int* end, int length)
    {
        int* start = end - length;
        long sum = 0;
        for (int i = 0; i < length; i++)
        {
            sum += start[i];
        }

        return sum + (end - length)[0] + end[-1];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SumWalkingDown(int* start, int* end)
    {
        long sum = 0;
        for (int* p = end - 1; p >= start; p--)
        {
            sum = (sum * 3) + *p;
        }

        return sum;
    }

    // The pointers are outside of the null region, and the accesses are in it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadAfter(int* p)
    {
        long value = p[1];
        s_pointerEffects++;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteBefore(byte* p)
    {
        p[-1024] = 1;
        s_pointerEffects++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SumFromOne(int* p, int count)
    {
        int* one = p - 1;
        long sum = 0;
        for (int i = 1; i <= count; i++)
        {
            sum += one[i];
        }

        s_pointerEffects++;
        return sum + one[1];
    }

    private static void CheckNullPointer(Action access, string what, int effects = 0)
    {
        s_pointerEffects = 0;
        bool thrown = false;
        try
        {
            access();
        }
        catch (NullReferenceException)
        {
            thrown = true;
        }

        Check(thrown, $"NullReferenceException of {what}");
        Check(s_pointerEffects == effects, $"side effects of {what}: {s_pointerEffects}");
    }

    private static void NullChecks()
    {
        foreach (int value in new[] { 0, 1, 7 })
        {
            int index = Opaque(value);
            CheckNullPointer(() => ReadByte(null, index), $"a byte read at {index}");
            CheckNullPointer(() => ReadChar(null, index), $"a char read after {index}");
            CheckNullPointer(() => ReadInt(null, index), $"an int read at {index}");
            CheckNullPointer(() => ReadLong(null, index), $"a long read at {index}");
            CheckNullPointer(() => ReadElement(null, index), $"a struct read at {index}");
            CheckNullPointer(() => WriteByte(null, index), $"a byte write at {index}");
            CheckNullPointer(() => WriteInt(null, index), $"an int write at {index}");
            CheckNullPointer(() => WriteLong(null, index), $"a long write at {index}");
            CheckNullPointer(() => WriteElement(null, index), $"a struct write at {index}");
        }

        // TODO-LLVM: for WASM and x64, the check is of the whole address, which one below zero passes, and a parameter is
        // only checked for null itself.
        bool checksPointer = !s_isWasm && (RuntimeInformation.ProcessArchitecture != Architecture.X64);
        for (int value = 0; value < (checksPointer ? 3 : 2); value++)
        {
            int which = Opaque(value);
            CheckNullPointer(() => ReadConstantIndexes(null, which), $"a read at constant index {which}");
        }

        for (int value = 0; value < (checksPointer ? 2 : 1); value++)
        {
            int which = Opaque(value);
            CheckNullPointer(() => WriteConstantIndexes(null, which), $"a write at constant index {which}");
        }

        if (checksPointer)
        {
            // Like in other runtimes, the addresses next to null are null pointers too.
            for (int value = 0; value < 3; value++)
            {
                int which = Opaque(value);
                CheckNullPointer(() => ReadConstantIndexes((int*)Opaque(8L), which), $"a read next to null at constant index {which}");
            }

            CheckNullPointer(() => ReadByte((byte*)Opaque(8L), Opaque(1)), "a byte read next to null");
        }

        CheckNullPointer(() => ReadAfter((int*)Opaque((nint)(-4))), "a read after the last address");
        CheckNullPointer(() => WriteBefore((byte*)Opaque((nint)1024)), "a write of null from an address after it");
        CheckNullPointer(() => SumFromOne(null, Opaque(4)), "a loop with indexes from one");
        CheckNullPointer(() => SumForward(null, Opaque(4)), "a loop of reads");
        // The first iteration counts its side effect before it writes.
        CheckNullPointer(() => FillInLoop(null, Opaque(2), 4), "a loop of writes", effects: 1);

        Check(SumForward(null, Opaque(0)) == 0, "loop with no iterations over a null pointer");
        Check(SumBackward(null, Opaque(0)) == 0, "backward loop with no iterations over a null pointer");

        ValidPointers();
        PointersInSums();
        NullReferences();
        ElementsInLocals();
        BoundedOffsets();
    }

    private static void ValidPointers()
    {
        int* buffer = stackalloc int[8];
        for (int i = 0; i < 8; i++)
        {
            buffer[i] = i + 1;
        }

        Check(SumFromOne(buffer, Opaque(4)) == 11, "loop with indexes from one");

        int* end = buffer + Opaque(8);
        Check(ReadInt(end, Opaque(-1)) == 8, "read before the end of a buffer");
        Check(ReadInt(end, Opaque(-8)) == 1, "read at the start from the end of a buffer");
        Check(ReadByte((byte*)end, Opaque(-4)) == 8, "byte read at a negative index");
        Check(ReadConstantIndexes(buffer + Opaque(3), 2) == 1, "read at a constant negative index");
        Check(SumBackward(end, Opaque(8)) == 36, "loop of reads at negative indexes");
        Check(SumFromStart(end, Opaque(8)) == 36 + 1 + 8, "pointer computed as the end minus the length");
        Check(SumFromStart(end, Opaque(1)) == 24, "pointer to the last element");

        long walked = SumWalkingDown(buffer, end);
        long expected = 0;
        for (int i = 8; i >= 1; i--)
        {
            expected = (expected * 3) + i;
        }

        Check(walked == expected, $"pointer walked down to the start: {walked}, expected {expected}");

        WriteInt(end, Opaque(-2));
        Check(buffer[6] == 1, "write at a negative index");

        PointerElement* elements = stackalloc PointerElement[4];
        FillInLoop(elements + 2, Opaque(-2), 4);
        Check((elements[0].Second == -2) && (elements[3].Second == 1), "loop of writes around a pointer");
        Check(ReadElement(elements + 4, Opaque(-4)) == -2, "struct read at a negative index");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadPage(long page, long offset) => *(int*)((page << 12) + offset);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadScaled(long start, long index) => *(int*)(start + (index * sizeof(int)));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadCompressed(long start, uint compressed) => *(int*)(start + ((long)compressed << 3));

    // Either part of a sum of integers can be the pointer, and the other part can be zero.
    private static void PointersInSums()
    {
        byte* memory = stackalloc byte[2 * 4096];
        int* page = (int*)(((nint)memory + 4095) & ~4095);
        long address = (nint)page;
        page[0] = 11;
        page[1] = 12;

        Check(ReadPage(address >> 12, Opaque(0L)) == 11, "address from a page number and no offset");
        Check(ReadPage(address >> 12, Opaque(4L)) == 12, "address from a page number and an offset");
        Check(ReadPage(Opaque(0L), address) == 11, "address as the offset from page zero");
        Check(ReadScaled(Opaque(0L), address / sizeof(int)) == 11, "address as an index from zero");
        Check(ReadScaled(address, Opaque(0L)) == 11, "address plus index zero");
        Check(ReadCompressed(address, Opaque(0u)) == 11, "address plus a compressed zero");
        CheckNullPointer(() => ReadScaled(0, Opaque(0L)), "a read at index zero from zero");

        // On some targets, the stack of the main thread is low enough for these.
        if ((address >> 3) <= uint.MaxValue)
        {
            Check(ReadCompressed(Opaque(0L), (uint)(address >> 3)) == 11, "compressed address from zero");
        }

        if ((address / sizeof(int)) < int.MaxValue)
        {
            Check(ReadInt((int*)Opaque(0L), (int)(address / sizeof(int))) == 11, "address as an int index from zero");
            Check(ReadInt((int*)Opaque(0L), (int)(address / sizeof(int)) + 1) == 12, "next address as an int index");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadUnlessNull(ref int value) => Unsafe.IsNullRef(ref value) ? -1 : value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadSelected(int[] array, int index)
    {
        ref int selected = ref Unsafe.NullRef<int>();
        if (index >= 0)
        {
            selected = ref array[index];
        }

        return Unsafe.IsNullRef(ref selected) ? -1 : selected;
    }

    private struct FieldPair
    {
        public int First;
        public int Second;
    }

    // The JIT keeps the address of the element in a local, as both fields need it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddToElements(ref FieldPair pairs, int first, int count)
    {
        for (int i = first; i < first + count; i++)
        {
            ref FieldPair pair = ref Unsafe.Add(ref pairs, i);
            pair.First += 1;
            pair.Second += 2;
            s_pointerEffects++;
        }
    }

    // The same for an address that comes from a pointer.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddToNextElements(FieldPair* pairs, int count)
    {
        for (int i = 0; i < count; i++, pairs++)
        {
            ref FieldPair pair = ref pairs[1];
            pair.First += 1;
            pair.Second += 2;
            s_pointerEffects++;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddSpans(Span<FieldPair> left, Span<FieldPair> right)
    {
        for (int i = 0; i < left.Length; i++)
        {
            left[i].First += right[i].First;
            left[i].Second += right[i].Second;
        }
    }

    // Goes through the elements of several spans, which can start at a null reference. A new enumerator has a null
    // reference too, but no elements left.
    private ref struct PairRows
    {
        private readonly FieldPair[][] _chunks;
        private int _chunk;
        private int _row;
        private int _count;
        private ref FieldPair _current;

        public PairRows(FieldPair[][] chunks, int count)
        {
            _chunks = chunks;
            _count = count;
        }

        public readonly PairRows GetEnumerator() => this;

        public readonly ref FieldPair Current => ref _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (++_row < _count)
            {
                _current = ref Unsafe.Add(ref _current, 1);
                return true;
            }

            while (_chunk < _chunks.Length)
            {
                FieldPair[] chunk = _chunks[_chunk++];
                if ((chunk == null) || (chunk.Length != 0))
                {
                    _current = ref (chunk == null) ? ref Unsafe.NullRef<FieldPair>() : ref chunk[0];
                    _row = 0;
                    _count = (chunk == null) ? 2 : chunk.Length;
                    return true;
                }
            }

            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumRows(FieldPair[][] chunks)
    {
        int sum = 0;
        foreach (ref FieldPair pair in new PairRows(chunks, 0))
        {
            sum += pair.First + pair.Second;
            pair.First = 0;
            s_pointerEffects++;
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumStartedRows(FieldPair[][] chunks)
    {
        int sum = 0;
        foreach (ref FieldPair pair in new PairRows(chunks, 5))
        {
            sum += pair.First + pair.Second;
            s_pointerEffects++;
        }

        return sum;
    }

    // The second pointer moves with the rows or stays at one shared element.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SumShared(int[] counts, FieldPair[] shared, bool moves)
    {
        ref FieldPair current = ref Unsafe.NullRef<FieldPair>();
        int sum = 0;
        int chunk = 0;
        int row = 0;
        int count = 0;
        while (true)
        {
            if (++row < count)
            {
                if (moves)
                {
                    current = ref Unsafe.Add(ref current, 1);
                }
            }
            else
            {
                if (chunk == counts.Length)
                {
                    return sum;
                }

                count = counts[chunk++];
                row = 0;
                current = ref (chunk == 3) ? ref Unsafe.NullRef<FieldPair>() : ref shared[0];
            }

            sum += current.First + current.Second;
            s_pointerEffects++;
        }
    }

    private static FieldPair[] CreatePairs(int count)
    {
        var pairs = new FieldPair[count];
        for (int i = 0; i < count; i++)
        {
            pairs[i] = new FieldPair { First = i, Second = 1 };
        }

        return pairs;
    }

    private static void ElementsInLocals()
    {
        foreach (int index in new[] { 0, 3, 1 << 20 })
        {
            CheckNullPointer(() => AddToElements(ref Unsafe.NullRef<FieldPair>(), Opaque(index), 3),
                             $"an element at {index} in a local");
        }

        CheckNullPointer(() => AddToNextElements(null, Opaque(3)), "an element after a null pointer in a local");
        FieldPair* pairs = stackalloc FieldPair[4];
        new Span<FieldPair>(pairs, 4).Clear();
        AddToNextElements(pairs, Opaque(3));
        Check((pairs[0].First == 0) && (pairs[1].First == 1) && (pairs[3].First == 1) && (pairs[3].Second == 2),
              "sums of elements after a pointer");

        FieldPair[] left = CreatePairs(9);
        FieldPair[] right = CreatePairs(9);
        AddToElements(ref left[4], Opaque(-4), 9);
        AddSpans(left, right);
        AddSpans(default, right);
        AddSpans(default, default);
        for (int i = 0; i < left.Length; i++)
        {
            Check((left[i].First == 2 * i + 1) && (left[i].Second == 4), $"sums of element {i}");
        }

        Check(SumRows([CreatePairs(0), CreatePairs(3), CreatePairs(0), CreatePairs(1), CreatePairs(5)]) == 6 + 1 + 15,
              "sum of the rows of several chunks");
        Check(SumRows([]) == 0, "sum of the rows of no chunks");
        Check(SumShared([4, 2], CreatePairs(4), true) == 10 + 3, "sum of elements next to the rows");
        Check(SumShared([4, 2], CreatePairs(1), false) == 6, "sum of a shared element");
        CheckNullPointer(() => SumShared([4, 2, 3], CreatePairs(4), true), "a null element next to the rows", 6);
        CheckNullPointer(() => SumShared([4, 2, 3], CreatePairs(4), false), "a null shared element", 6);
        CheckNullPointer(() => SumRows([CreatePairs(3), null]), "a null chunk after another one", 3);
        CheckNullPointer(() => SumRows([null, CreatePairs(3)]), "a null chunk");
        CheckNullPointer(() => SumStartedRows([CreatePairs(3)]), "a new enumerator that has elements left");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadReference(ref int value) => value;

    // Like a copy of a few bytes: the end needs no check of its own, as the start was read and the length is small.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CopyEnds(ref byte destination, ref byte source, nuint length)
    {
        ref byte sourceEnd = ref Unsafe.Add(ref source, length);
        ref byte destinationEnd = ref Unsafe.Add(ref destination, length);
        if (length <= 16)
        {
            if (length >= 8)
            {
                Unsafe.WriteUnaligned(ref destination, Unsafe.ReadUnaligned<long>(ref source));
                s_pointerEffects++;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destinationEnd, -8),
                                      Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref sourceEnd, -8)));
            }

            return Unsafe.Add(ref destinationEnd, -1);
        }

        return -1;
    }

    private static void BoundedOffsets()
    {
        byte* source = stackalloc byte[16];
        byte* destination = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            source[i] = (byte)(i + 1);
        }

        for (int length = 8; length <= 16; length++)
        {
            int size = Opaque(length);
            new Span<byte>(destination, 16).Clear();
            Check(CopyEnds(ref *destination, ref *source, (nuint)size) == size, $"last byte of a copy of {size} bytes");
            Check(new ReadOnlySpan<byte>(destination, size).SequenceEqual(new ReadOnlySpan<byte>(source, size)),
                  $"copy of {size} bytes");
        }

        CheckNullPointer(() => CopyEnds(ref *(byte*)Opaque((nint)source), ref Unsafe.NullRef<byte>(), 12), "a copy from null");
        CheckNullPointer(() => CopyEnds(ref Unsafe.NullRef<byte>(), ref *(byte*)Opaque((nint)source), 12), "a copy to null");
    }

    private sealed class FourInts
    {
        public int First, Second, Third, Fourth;
    }

    // The span lives into the handler, so its reference is loaded from the shadow stack again. That reference is the null
    // object plus the offset of the field.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadThroughSpan(FourInts value, bool throws)
    {
        Span<int> span = MemoryMarshal.CreateSpan(ref value.First, 4);
        int result = span[0];
        try
        {
            ThrowIf(throws);
        }
        catch (InvalidOperationException)
        {
            result += span[1];
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowIf(bool throws)
    {
        if (throws)
        {
            throw new InvalidOperationException();
        }
    }

    private static void NullReferences()
    {
        Check(ReadThroughSpan(new FourInts { First = 3, Second = 4 }, Opaque(true)) == 7, "span over the fields of an object");
        CheckNullPointer(() => ReadThroughSpan(null, false), "a read of a span over the fields of null");

        int[] array = { 5, 6 };
        Check(ReadUnlessNull(ref Unsafe.NullRef<int>()) == -1, "null reference argument");
        Check(ReadUnlessNull(ref array[Opaque(1)]) == 6, "reference argument");
        Check(ReadSelected(array, Opaque(-1)) == -1, "null reference local");
        Check(ReadSelected(array, Opaque(0)) == 5, "reference local");
        CheckNullPointer(() => ReadReference(ref Unsafe.NullRef<int>()), "a read of a null reference");
    }
}
