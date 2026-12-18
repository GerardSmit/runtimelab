// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

internal static class VectorBench
{
    [DllImport("__Internal", EntryPoint = "smoke_report")]
    private static extern void Report(int stage, int detail);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DividePair(ref byte x, ref byte y, ref byte z)
    {
        Vector64<float> left = Unsafe.ReadUnaligned<Vector64<float>>(ref x);
        Vector64<float> right = Unsafe.ReadUnaligned<Vector64<float>>(ref y);
        Unsafe.WriteUnaligned(ref z, left / right);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> Permute(Vector128<int> values, Vector128<int> indices)
        => Vector128.Shuffle(values, indices);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CheckWordLanes()
    {
        // Use scalar comparisons so a second vector constant cannot mask an endian error.
        var words = Vector128.Create(0x10203040, -1234567, 0x11223344, int.MinValue);
        var shuffled = Permute(words, Vector128.Create(2, 0, 3, 1));
        if (shuffled.GetElement(0) != 0x11223344 || shuffled.GetElement(1) != 0x10203040 ||
            shuffled.GetElement(2) != int.MinValue || shuffled.GetElement(3) != -1234567)
            return false;

        // A byte-based lookup can incorrectly wrap these selectors to valid indices.
        var invalid = Permute(words, Vector128.Create(64, 256, int.MinValue, int.MaxValue));
        if (invalid != Vector128<int>.Zero)
            return false;

        var bits = Vector128.Create(0x7FC12345, int.MinValue, 0x3F800000, 1);
        var result = Vector128.Shuffle(bits.AsSingle(), Vector128.Create(1, 0, 3, 2)).AsInt32();
        return result.GetElement(0) == int.MinValue && result.GetElement(1) == 0x7FC12345 &&
               result.GetElement(2) == 1 && result.GetElement(3) == 0x3F800000;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CheckEquality()
    {
        byte[] left = new byte[69];
        byte[] right = new byte[69];
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                Span<byte> a = left.AsSpan(i, 65);
                Span<byte> b = right.AsSpan(j, 65);
                if (!a.SequenceEqual(b))
                    return false;
                for (int k = 0; k < a.Length; k++)
                {
                    b[k] = 1;
                    if (a.SequenceEqual(b))
                        return false;
                    b[k] = 0;
                }
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CheckMove(byte[] buffer, int source, int destination, int count)
    {
        for (int i = 0; i < buffer.Length; i++)
            buffer[i] = unchecked((byte)(i * 37 + (i >> 8)));

        buffer.AsSpan(source, count).CopyTo(buffer.AsSpan(destination, count));
        for (int i = 0; i < buffer.Length; i++)
        {
            int original = (uint)(i - destination) < (uint)count ? source + i - destination : i;
            if (buffer[i] != unchecked((byte)(original * 37 + (original >> 8))))
                return false;
        }
        return true;
    }

    private static bool CheckMoves()
    {
        byte[] buffer = new byte[2064];
        foreach (int count in new[] { 0, 1, 63, 64, 65, 511, 512, 513, 1024, 2049 })
        {
            for (int offset = 0; offset < 4; offset++)
            {
                if (!CheckMove(buffer, offset, offset, count) ||
                    !CheckMove(buffer, offset, offset + 1, count) ||
                    !CheckMove(buffer, offset + 1, offset, count) ||
                    !CheckMove(buffer, offset, offset + 4, count) ||
                    !CheckMove(buffer, offset + 4, offset, count))
                    return false;
            }
        }
        return CheckMove(buffer, 1, 1031, 1025);
    }

    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
        const int Count = 256;
        var a = new float[Count];
        var b = new float[Count];
        var dst = new float[Count];
        var bytes = new byte[1024];
        var copy = new byte[bytes.Length];
        for (int i = 0; i < Count; i++)
        {
            a[i] = i % 11 - 5;
            b[i] = i % 5 + 1;
        }
        bytes[^1] = 42;
        bytes.CopyTo(copy, 0);
        Report(200, (Vector.IsHardwareAccelerated ? 1 : 0) | (Vector128.IsHardwareAccelerated ? 2 : 0)
                    | (Vector64.IsHardwareAccelerated ? 4 : 0));
#if VECTOR_BENCH_WARMUP
        // Warm the entire suite before sampling so emulator compilation of
        // one operation does not overlap timing of the next operation.
        for (int pass = 0; pass < 4; pass++)
        {
            for (int mode = 0; mode < 14; mode++)
            {
                int checksum = Compute(mode, a, b, dst, bytes, copy);
                int warmup = 0;
                for (int run = 0; run < 512; run++)
                    warmup = unchecked(warmup + Compute(mode, a, b, dst, bytes, copy));
                if (warmup != unchecked(checksum * 512))
                    return 600 + mode;
            }
        }
#endif
        for (int mode = 0; mode < 14; mode++)
        {
            int checksum = Compute(mode, a, b, dst, bytes, copy);
            if (!Check(mode, a, b, dst, checksum))
                return 300 + mode;

            long best = long.MaxValue;
            int sum = 0;
            for (int sample = 0; sample < 3; sample++)
            {
                long start = Stopwatch.GetTimestamp();
                for (int run = 0; run < 64; run++)
                    sum = unchecked(sum + Compute(mode, a, b, dst, bytes, copy));
                best = Math.Min(best, Stopwatch.GetTimestamp() - start);
            }
            if (sum != unchecked(checksum * 192))
                return 400 + mode;
            Report(201 + mode, (int)Stopwatch.GetElapsedTime(0, best).TotalMicroseconds);
        }

        // The aligned and unaligned paths must both read the operands before the overlapping store.
        Span<byte> storage = stackalloc byte[13];
        for (int offset = 0; offset <= 1; offset++)
        {
            Unsafe.WriteUnaligned(ref storage[offset], Vector64.Create(12f, -4f));
            Unsafe.WriteUnaligned(ref storage[offset + 8], 2f);
            DividePair(ref storage[offset], ref storage[offset + 4], ref storage[offset + 4]);
            if (Unsafe.ReadUnaligned<Vector64<float>>(ref storage[offset + 4]) != Vector64.Create(-3f, -2f))
                return 501;
        }

        if (Permute(Vector128.Create(11, 22, 33, 44), Vector128.Create(3, -1, 4, 0)) != Vector128.Create(44, 0, 0, 11))
            return 502;

        if (!CheckWordLanes())
            return 503;
        if (!CheckEquality())
            return 504;
        if (!CheckMoves())
            return 505;

        return 100;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Compute(int mode, float[] a, float[] b, float[] dst, byte[] bytes, byte[] copy)
    {
        if (mode == 0) return bytes.AsSpan().IndexOf((byte)42);
        if (mode == 1) return bytes.AsSpan().SequenceEqual(copy) ? 1 : 0;
        if (mode == 2)
        {
            bytes.AsSpan().CopyTo(copy);
            return copy[^1];
        }
        if (mode == 3)
        {
            uint hash = 0;
            foreach (byte value in bytes)
                hash = BitOperations.RotateLeft(hash, 5) ^ value;
            return (int)hash;
        }
        return mode switch
        {
            4 => Apply<Motion>(a, b, dst),
            5 => Apply<Divide>(a, b, dst),
            6 => Apply<Dot>(a, b, dst),
            7 => Apply<Scale>(a, b, dst),
            8 => Apply<Shuffle>(a, b, dst),
            9 => Apply<MultiplyAdd>(a, b, dst),
            10 => Apply<Transform>(a, b, dst),
            11 => Apply<Rotate>(a, b, dst),
            12 => Apply<Pair>(a, b, dst),
            _ => Apply<Select>(a, b, dst),
        };
    }

    private interface IKernel
    {
        static abstract Vector128<float> Invoke(Vector128<float> p, Vector128<float> q);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Apply<T>(float[] a, float[] b, float[] dst) where T : struct, IKernel
    {
        ref float x = ref MemoryMarshal.GetArrayDataReference(a);
        ref float y = ref MemoryMarshal.GetArrayDataReference(b);
        ref float z = ref MemoryMarshal.GetArrayDataReference(dst);
        for (int i = 0; i < a.Length; i += 4)
        {
            var p = Vector128.LoadUnsafe(ref x, (nuint)i);
            var q = Vector128.LoadUnsafe(ref y, (nuint)i);
            Vector128.StoreUnsafe(T.Invoke(p, q), ref z, (nuint)i);
        }
        return BitConverter.SingleToInt32Bits(dst[7]);
    }

    private readonly struct Motion : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => p * q + p - q;
    }

    private readonly struct Divide : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => Vector128.Abs(p) / q;
    }

    private readonly struct Dot : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => Vector128.Create(Vector128.Dot(p, q));
    }

    private readonly struct Scale : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => p * q.GetElement(1);
    }

    private readonly struct Shuffle : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => Vector128.Shuffle(p, Vector128.Create(2, 3, 0, 1));
    }

    private readonly struct MultiplyAdd : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => Vector128.MultiplyAddEstimate(p, q, p);
    }

    private readonly struct Transform : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => Vector4.Transform(p.AsVector4(), Matrix).AsVector128();
    }

    private readonly struct Rotate : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => Vector4.Transform(p.AsVector4(), Rotation).AsVector128();
    }

    private readonly struct Pair : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => Vector128.Create(p.GetLower() + q.GetLower(), p.GetUpper() + q.GetUpper());
    }

    private readonly struct Select : IKernel
    {
        public static Vector128<float> Invoke(Vector128<float> p, Vector128<float> q)
            => Vector128.ConditionalSelect(Vector128.GreaterThan(p, q), p, q);
    }

    private static readonly Matrix4x4 Matrix = new(1, 0, 0, 0, 0, 2, 0, 0, 0, 0, 3, 0, 4, 5, 6, 1);
    private static readonly Quaternion Rotation = new(0, 0, 1, 0);

    private static bool Check(int mode, float[] a, float[] b, float[] dst, int checksum)
    {
        if (mode < 4)
            return checksum == (mode == 0 ? 1023 : mode == 1 ? 1 : 42);

        for (int i = 0; i < a.Length; i++)
        {
            int lane = i % 4;
            int start = i - lane;
            float dot = 0;
            for (int j = start; j < start + 4; j++)
                dot += a[j] * b[j];
            float expected = mode switch
            {
                4 => a[i] * b[i] + a[i] - b[i],
                5 => MathF.Abs(a[i]) / b[i],
                6 => dot,
                7 => a[i] * b[start + 1],
                8 => a[i ^ 2],
                9 => a[i] * b[i] + a[i],
                10 => lane == 3 ? a[i] : a[i] * (lane + 1) + a[start + 3] * (lane + 4),
                11 => lane < 2 ? -a[i] : a[i],
                12 => a[i] + b[i],
                _ => MathF.Max(a[i], b[i])
            };
            if (dst[i] != expected)
                return false;
        }
        return true;
    }
}
