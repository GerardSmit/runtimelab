// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.X86
{
    [CLSCompliant(false)]
    public abstract class X86Base
    {
        internal X86Base() { }

        public static bool IsSupported => true;

        internal static uint BitScanForward(uint value) => (uint)BitOperations.TrailingZeroCount(value);
        internal static uint BitScanReverse(uint value) => 31u ^ (uint)BitOperations.LeadingZeroCount(value);

        public static unsafe (int Eax, int Ebx, int Ecx, int Edx) CpuId(int functionId, int subFunctionId)
        {
            int* info = stackalloc int[4];
            CpuId(info, functionId, subFunctionId);
            return (info[0], info[1], info[2], info[3]);
        }

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpX86CpuId")]
        private static extern unsafe void CpuId(int* info, int functionId, int subFunctionId);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpX86Pause")]
        public static extern void Pause();

        [Experimental(Experimentals.X86BaseDivRemDiagId, UrlFormat = Experimentals.SharedUrlFormat)]
        public static (uint Quotient, uint Remainder) DivRem(uint lower, uint upper, uint divisor)
        {
            (ulong quotient, ulong remainder) = Math.DivRem(((ulong)upper << 32) | lower, divisor);
            return (checked((uint)quotient), (uint)remainder);
        }

        [Experimental(Experimentals.X86BaseDivRemDiagId, UrlFormat = Experimentals.SharedUrlFormat)]
        public static (int Quotient, int Remainder) DivRem(uint lower, int upper, int divisor)
        {
            (long quotient, long remainder) = Math.DivRem(((long)upper << 32) | lower, divisor);
            return (checked((int)quotient), (int)remainder);
        }

        [Experimental(Experimentals.X86BaseDivRemDiagId, UrlFormat = Experimentals.SharedUrlFormat)]
        public static (nuint Quotient, nuint Remainder) DivRem(nuint lower, nuint upper, nuint divisor)
        {
            if (X64.IsSupported)
            {
                (ulong quotient, ulong remainder) = X64.DivRem(lower, upper, divisor);
                return ((nuint)quotient, (nuint)remainder);
            }
            return DivRem((uint)lower, (uint)upper, (uint)divisor);
        }

        [Experimental(Experimentals.X86BaseDivRemDiagId, UrlFormat = Experimentals.SharedUrlFormat)]
        public static (nint Quotient, nint Remainder) DivRem(nuint lower, nint upper, nint divisor)
        {
            if (X64.IsSupported)
            {
                (long quotient, long remainder) = X64.DivRem(lower, upper, divisor);
                return ((nint)quotient, (nint)remainder);
            }
            return DivRem((uint)lower, (int)upper, (int)divisor);
        }

        public abstract class X64
        {
            internal X64() { }

            public static bool IsSupported => Environment.Is64BitProcess;

            internal static ulong BitScanForward(ulong value) => (ulong)BitOperations.TrailingZeroCount(value);
            internal static ulong BitScanReverse(ulong value) => 63ul ^ (ulong)BitOperations.LeadingZeroCount(value);

            [Experimental(Experimentals.X86BaseDivRemDiagId, UrlFormat = Experimentals.SharedUrlFormat)]
            public static unsafe (ulong Quotient, ulong Remainder) DivRem(ulong lower, ulong upper, ulong divisor)
            {
#if TARGET_64BIT
                // DIV faults on either condition. Throw in managed code before entering the helper.
                if (divisor == 0)
                    throw new DivideByZeroException();
                if (upper >= divisor)
                    throw new OverflowException();
                ulong remainder;
                ulong quotient = Divide(lower, upper, divisor, &remainder);
                return (quotient, remainder);
#else
                throw new PlatformNotSupportedException();
#endif
            }

            [Experimental(Experimentals.X86BaseDivRemDiagId, UrlFormat = Experimentals.SharedUrlFormat)]
            public static (long Quotient, long Remainder) DivRem(ulong lower, long upper, long divisor)
            {
                // Divide the magnitudes, then restore the signs. Int128.DivRem uses
                // X86Base itself and cannot serve as the implementation of this API.
                bool negative = upper < 0;
                if (negative)
                {
                    lower = 0 - lower;
                    upper = ~upper + (lower == 0 ? 1 : 0);
                }
                (ulong quotient, ulong remainder) = DivRem(lower, (ulong)upper, (ulong)(divisor < 0 ? -divisor : divisor));
                bool negateQuotient = negative != (divisor < 0);
                if (quotient > (negateQuotient ? 1ul << 63 : long.MaxValue))
                    throw new OverflowException();
                return (negateQuotient ? -(long)quotient : (long)quotient, negative ? -(long)remainder : (long)remainder);
            }

            internal static (ulong Lower, ulong Upper) BigMul(ulong left, ulong right) => (left * right, MultiplyHigh(left, right));
            internal static (long Lower, long Upper) BigMul(long left, long right) => (left * right, MultiplyHigh(left, right));

#if TARGET_64BIT
            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpX86Divide")]
            private static extern unsafe ulong Divide(ulong lower, ulong upper, ulong divisor, ulong* remainder);

            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpMultiplyHigh")]
            private static extern ulong MultiplyHigh(ulong left, ulong right);

            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpMultiplyHighSigned")]
            private static extern long MultiplyHigh(long left, long right);
#else
            private static ulong MultiplyHigh(ulong left, ulong right) => throw new PlatformNotSupportedException();
            private static long MultiplyHigh(long left, long right) => throw new PlatformNotSupportedException();
#endif
        }
    }
}
