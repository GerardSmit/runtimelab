// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

// Both compilers build this source directly. Each stream has room for
// 256 unaligned 32-byte blocks. Keep outputs disjoint from both inputs.
internal static unsafe class SimdWorkloads
{
    private const int First = 512;
    private const int Second = First + 8192;
    private const int Output = Second + 8192;
    internal const int Bytes = Output + 8192;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void NumericsIndices(byte* p)
    {
        // Copy the entire hardware-sized Vector<T>, including lanes beyond its declared fields.
        var value = Vector<int>.Indices + new Vector<int>(Unsafe.ReadUnaligned<int>(p));
        Unsafe.WriteUnaligned(p + 320, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SseSum(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector128<int>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            x = Sse2.Add(x, Unsafe.ReadUnaligned<Vector128<int>>(p + First + i * 16));
        }
        Unsafe.WriteUnaligned(p + 320, x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ByteMax(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<byte>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            x = Avx2.Max(x, Unsafe.ReadUnaligned<Vector256<byte>>(p + First + i * 32));
        }
        Unsafe.WriteUnaligned(p + 320, x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SumSquares(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<short>>(p);
        var sum = x.AsInt32();
        for (int i = 0; i < p[128]; i++)
        {
            var v = Unsafe.ReadUnaligned<Vector256<short>>(p + First + i * 32);
            sum = Avx2.Add(sum, Avx2.MultiplyAddAdjacent(v, v));
        }
        Unsafe.WriteUnaligned(p + 320, sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ByteSad(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<byte>>(p);
        var sum = x.AsUInt64();
        for (int i = 0; i < p[128]; i++)
        {
            var a = Unsafe.ReadUnaligned<Vector256<byte>>(p + First + i * 32);
            var b = Unsafe.ReadUnaligned<Vector256<byte>>(p + Second + i * 32);
            sum = Avx2.Add(sum, Avx2.SumAbsoluteDifferences(a, b).AsUInt64());
        }
        Unsafe.WriteUnaligned(p + 320, sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void FmaDot(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<float>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            var a = Unsafe.ReadUnaligned<Vector256<float>>(p + First + i * 32);
            var b = Unsafe.ReadUnaligned<Vector256<float>>(p + Second + i * 32);
            x = Fma.MultiplyAdd(a, b, x);
        }
        Unsafe.WriteUnaligned(p + 320, x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void AesRounds(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector128<byte>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            x = Aes.Encrypt(x, Unsafe.ReadUnaligned<Vector128<byte>>(p + First + i * 16));
        }
        Unsafe.WriteUnaligned(p + 320, x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Saturate(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<byte>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            var v = Unsafe.ReadUnaligned<Vector256<byte>>(p + First + i * 32);
            Unsafe.WriteUnaligned(p + Output + i * 32, Avx2.AddSaturate(v, x));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ByteShuffle(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<byte>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            var v = Unsafe.ReadUnaligned<Vector256<byte>>(p + First + i * 32);
            Unsafe.WriteUnaligned(p + Output + i * 32, Avx2.Shuffle(v, x));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void FloatScale(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<float>>(p);
        var y = Unsafe.ReadUnaligned<Vector256<float>>(p + 64);
        for (int i = 0; i < p[128]; i++)
        {
            var v = Unsafe.ReadUnaligned<Vector256<float>>(p + First + i * 32);
            Unsafe.WriteUnaligned(p + Output + i * 32, Fma.MultiplyAdd(v, x, y));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RotateHash(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<uint>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            x = Avx2.Xor(x, Unsafe.ReadUnaligned<Vector256<uint>>(p + First + i * 32));
            x = Avx2.Or(Avx2.ShiftLeftLogical(x, 7), Avx2.ShiftRightLogical(x, 25));
        }
        Unsafe.WriteUnaligned(p + 320, x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RotateWords(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<ushort>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            x = Avx2.Xor(x, Unsafe.ReadUnaligned<Vector256<ushort>>(p + First + i * 32));
            x = Avx2.Or(Avx2.ShiftRightLogical(x, 3), Avx2.ShiftLeftLogical(x, 13));
        }
        Unsafe.WriteUnaligned(p + 320, x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RotateLongs(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<ulong>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            x = Avx2.Xor(x, Unsafe.ReadUnaligned<Vector256<ulong>>(p + First + i * 32));
            x = Avx2.Or(Avx2.ShiftRightLogical(x, 45), Avx2.ShiftLeftLogical(x, 19));
        }
        Unsafe.WriteUnaligned(p + 320, x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void LaneSwap(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<int>>(p);
        for (int i = 0; i < p[128]; i++)
        {
            x = Avx2.Add(x, Avx2.Permute2x128(x, x, 0x01));
            x = Avx2.Shuffle(x, 0x39);
        }
        Unsafe.WriteUnaligned(p + 320, x);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Butterfly(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<long>>(p);
        var y = Unsafe.ReadUnaligned<Vector256<long>>(p + 64);
        for (int i = 0; i < p[128]; i++)
        {
            var t = Avx2.Permute2x128(x, y, 0x03);
            x = Avx2.Xor(x, y);
            y = Avx2.Subtract(y, t);
        }
        Unsafe.WriteUnaligned(p + 320, x);
        Unsafe.WriteUnaligned(p + 352, y);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void WordMix(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<ushort>>(p);
        var y = Unsafe.ReadUnaligned<Vector256<ushort>>(p + 64);
        for (int i = 0; i < p[128]; i++)
        {
            var t = Avx2.Permute2x128(y, x, 0x21);
            x = Avx2.Xor(Avx2.ShuffleLow(x, 0x1B), t);
            y = Avx2.Add(x, y);
        }
        Unsafe.WriteUnaligned(p + 320, x);
        Unsafe.WriteUnaligned(p + 352, y);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void MultiplyHash(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector256<int>>(p);
        var y = Unsafe.ReadUnaligned<Vector256<int>>(p + 64);
        for (int i = 0; i < p[128]; i++)
        {
            x = Avx2.MultiplyLow(Avx2.Xor(x, y), Avx2.Shuffle(x, 0xB1));
        }
        Unsafe.WriteUnaligned(p + 320, x);
    }
}
