// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static partial class Program
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Packed
    {
        public int Number;
        public byte Tag;
    }

    private struct Holder
    {
        public Packed Value;
    }

    // Fields of "Pack=1" structs at misaligned addresses, which are accessed as such (see test-alignment.py).
    private static void PackedFields()
    {
        var array = new Packed[4];
        AddToElements(array, 3);
        AddToElements(array, 3);
        Check((array[3].Number == 4) && (array[2].Number == 0), $"element: {array[3].Number}");

        var holders = new Holder[2];
        AddToNested(holders, 1);
        Check(holders[1].Value.Number == 5, $"nested field: {holders[1].Value.Number}");

        Check(ThrowsNullReference(() => { AddToElements(null, 0); return 0; }), "null array");
        Check(ThrowsNullReference(() => { AddToField(ref Unsafe.NullRef<Packed>()); return 0; }), "null byref");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddToElements(Packed[] array, int index)
    {
        array[index].Number += 1;
        array[index].Number++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddToNested(Holder[] array, int index) => array[index].Value.Number += 5;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddToField(ref Packed value) => value.Number += 1;
}
