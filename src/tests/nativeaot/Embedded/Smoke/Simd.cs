// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace EmbeddedSmoke
{
    internal static class Simd
    {
        internal static string? Run()
        {
            // Both inputs must be read before writing either half of the result.
            System.Span<byte> data = stackalloc byte[21];
            for (int offset = 0; offset <= 1; offset++)
            {
                ref float x = ref Unsafe.As<byte, float>(ref data[offset]);
                ref float y = ref Unsafe.Add(ref x, 1);
                Vector128.StoreUnsafe(Vector128.Create(1f, -2f, 3f, 4f), ref x);
                Unsafe.WriteUnaligned(ref data[offset + 16], 5f);
                Transform(ref x, ref y);
                if (Vector128.LoadUnsafe(ref y) != Vector128.Create(1f, -11f, 11f, 19f))
                    return "Incorrect overlapping float transform";
                MultiplyAdd(ref x, ref y);
                if (Vector128.LoadUnsafe(ref y) != Vector128.Create(2f, -10f, -132f, 220f))
                    return "Incorrect overlapping multiply-add estimate";
            }
            return Check(Vector128.Create(1f, -2f, 3f, 4f), Vector128.Create(5f, 6f, 7f, 8f));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MultiplyAdd(ref float x, ref float y)
        {
            Vector128<float> a = Vector128.LoadUnsafe(ref x);
            Vector128<float> b = Vector128.LoadUnsafe(ref y);
            Vector128.StoreUnsafe(Vector128.MultiplyAddEstimate(a, b, a), ref y);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Transform(ref float x, ref float y)
        {
            Vector128<float> a = Vector128.LoadUnsafe(ref x);
            Vector128<float> b = Vector128.LoadUnsafe(ref y);
            Vector128.StoreUnsafe(a * b + a - b, ref y);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string? Check(Vector128<float> a, Vector128<float> b)
        {
            if (a + b != Vector128.Create(6f, 4f, 10f, 12f) ||
                a - b != Vector128.Create(-4f, -8f, -4f, -4f) ||
                a * b != Vector128.Create(5f, -12f, 21f, 32f))
                return "Incorrect float lanes";

            Vector<float> x = a.AsVector();
            Vector<float> y = b.AsVector();
            if ((x * y + x - y).AsVector128() != Vector128.Create(1f, -20f, 17f, 28f))
                return "Incorrect Vector<float> lanes";

            Vector128<byte> bytes = Vector128.Create(0xff00fe01u).AsByte();
            if (bytes + Vector128.Create((byte)1) != Vector128.Create(0x0001ff02u).AsByte() ||
                bytes - Vector128.Create((byte)1) != Vector128.Create(0xfefffd00u).AsByte())
                return "Carry between byte lanes";

            Vector128<short> halves = Vector128.Create(0x7fff0000).AsInt16();
            if (halves + Vector128.Create((short)1) != Vector128.Create(0x80000001u).AsInt16() ||
                halves - Vector128.Create((short)1) != Vector128.Create(0x7ffeffff).AsInt16())
                return "Carry between halfword lanes";

            if (Vector128.Create(int.MinValue) * Vector128.Create(2) != Vector128<int>.Zero ||
                Vector128.Create(4.0) + Vector128.Create(0.5) != Vector128.Create(4.5))
                return "Incorrect integer multiply or double fallback";

            return null;
        }
    }
}
