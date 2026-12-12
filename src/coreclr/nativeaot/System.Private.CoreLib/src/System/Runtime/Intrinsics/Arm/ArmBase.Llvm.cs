// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Numerics;
using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.Arm
{
    [CLSCompliant(false)]
    public abstract class ArmBase
    {
        internal ArmBase() { }

        public static bool IsSupported => true;

        public static int LeadingZeroCount(int value) => LeadingZeroCount((uint)value);
        public static int LeadingZeroCount(uint value) => BitOperations.LeadingZeroCount(value);
        public static int LeadingZeroCount(nint value) => LeadingZeroCount((nuint)value);
        public static int LeadingZeroCount(nuint value) => BitOperations.LeadingZeroCount((ulong)value);

        public static int ReverseElementBits(int value) => (int)ReverseElementBits((uint)value);
        public static nint ReverseElementBits(nint value) => (nint)ReverseElementBits((nuint)value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmReverseBits64")]
        public static extern nuint ReverseElementBits(nuint value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmReverseBits32")]
        public static extern uint ReverseElementBits(uint value);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmYield")]
        public static extern void Yield();

        public abstract class Arm64
        {
            internal Arm64() { }

            public static bool IsSupported => true;

            // Count redundant copies of the sign bit, excluding the sign bit itself.
            public static int LeadingSignCount(int value) => BitOperations.LeadingZeroCount((uint)(value ^ (value >> 31))) - 1;
            public static int LeadingSignCount(long value) => LeadingZeroCount(value ^ (value >> 63)) - 1;
            public static int LeadingSignCount(nint value) => LeadingSignCount((long)value);
            public static int LeadingZeroCount(long value) => LeadingZeroCount((ulong)value);
            public static int LeadingZeroCount(ulong value) => BitOperations.LeadingZeroCount(value);
            public static long ReverseElementBits(long value) => (long)ReverseElementBits((ulong)value);

            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmReverseBits64")]
            public static extern ulong ReverseElementBits(ulong value);

            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpMultiplyHigh")]
            public static extern ulong MultiplyHigh(ulong left, ulong right);

            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpMultiplyHighSigned")]
            public static extern long MultiplyHigh(long left, long right);
        }
    }
}
