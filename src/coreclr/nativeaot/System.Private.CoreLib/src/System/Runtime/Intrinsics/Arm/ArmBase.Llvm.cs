// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.Llvm
{
    internal static class ArmBase
    {
        internal static int ReverseElementBits(int value) => (int)ReverseElementBits((uint)value);
        internal static nint ReverseElementBits(nint value) => (nint)ReverseElementBits((nuint)value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmReverseBits64")]
        internal static extern nuint ReverseElementBits(nuint value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmReverseBits32")]
        internal static extern uint ReverseElementBits(uint value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmYield")]
        internal static extern void Yield();

        internal static class Arm64
        {
            internal static long ReverseElementBits(long value) => (long)ReverseElementBits((ulong)value);

            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmReverseBits64")]
            internal static extern ulong ReverseElementBits(ulong value);

            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpMultiplyHigh")]
            internal static extern ulong MultiplyHigh(ulong left, ulong right);

            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpMultiplyHighSigned")]
            internal static extern long MultiplyHigh(long left, long right);
        }
    }
}
