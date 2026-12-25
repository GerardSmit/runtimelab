// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// A shuffle gives zero for each index that is out of range. PSHUFB of x86 only does that for an index of 128 or more,
// and uses the low four bits of the others, so the indices are changed first. What could go wrong: an index in range
// selects another element, or one just out of range selects an element. The indices are not constants, as LLVM uses
// other instructions for those.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

internal static partial class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<byte> ShuffleBytes(Vector128<byte> source, Vector128<byte> indices) =>
        Vector128.Shuffle(source, indices);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector64<byte> ShuffleBytes(Vector64<byte> source, Vector64<byte> indices) =>
        Vector64.Shuffle(source, indices);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<ushort> ShuffleWords(Vector128<ushort> source, Vector128<ushort> indices) =>
        Vector128.Shuffle(source, indices);

    // Selects from two vectors, as code for tables of 32 bytes does.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<byte> ShuffleBytes(Vector128<byte> lower, Vector128<byte> upper, Vector128<byte> indices) =>
        Vector128.Shuffle(lower, indices) | Vector128.Shuffle(upper, indices - Vector128.Create((byte)16));

    private static void VectorShuffles()
    {
        byte[] bytes = new byte[32];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(100 + i);
        }
        ReadOnlySpan<ushort> words = MemoryMarshal.Cast<byte, ushort>(bytes);
        Vector128<byte> lower = Vector128.Create<byte>(bytes.AsSpan(0, 16));
        Vector128<byte> upper = Vector128.Create<byte>(bytes.AsSpan(16, 16));
        Vector64<byte> half = Vector64.Create<byte>(bytes.AsSpan(0, 8));

        for (int index = 0; index <= byte.MaxValue; index++)
        {
            // Each element has another index.
            Vector128<byte> indices = Vector128.Create((byte)index) + Vector128<byte>.Indices;
            Vector128<byte> one = ShuffleBytes(lower, indices);
            Vector128<byte> two = ShuffleBytes(lower, upper, indices);
            Vector64<byte> small = ShuffleBytes(half, indices.GetLower());
            for (int i = 0; i < Vector128<byte>.Count; i++)
            {
                int selected = (byte)(index + i);
                Check(one[i] == ((selected < 16) ? bytes[selected] : 0), $"index {selected} of 16 bytes: {one[i]}");
                Check(two[i] == ((selected < 32) ? bytes[selected] : 0), $"index {selected} of 32 bytes: {two[i]}");
                if (i < Vector64<byte>.Count)
                {
                    Check(small[i] == ((selected < 8) ? bytes[selected] : 0), $"index {selected} of 8 bytes: {small[i]}");
                }
            }

            Vector128<ushort> wordResult = ShuffleWords(lower.AsUInt16(), Vector128.Create((ushort)(index * 257)));
            Check(wordResult[7] == ((index == 0) ? words[0] : 0), $"index {index * 257} of 8 words: {wordResult[7]}");
            wordResult = ShuffleWords(lower.AsUInt16(), Vector128.Create((ushort)index));
            Check(wordResult[7] == ((index < 8) ? words[index] : 0), $"index {index} of 8 words: {wordResult[7]}");
        }
    }
}
