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
        internal static string? Run() => Check(Vector128.Create(1f, -2f, 3f, 4f), Vector128.Create(5f, 6f, 7f, 8f));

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
