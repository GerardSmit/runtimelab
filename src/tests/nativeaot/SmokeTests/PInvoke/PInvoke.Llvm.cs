// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PInvokeTests
{
    internal partial class Program
    {
        private struct IntPair
        {
            public int X, Y;
        }

        private struct FloatWrapper
        {
            public float Value;
        }

        private struct BytePair
        {
            public byte X, Y;
        }

        private struct ByteTriple
        {
            public byte X, Y, Z;
        }

        private struct MixedValue
        {
            public double X;
            public long Y;
        }

        private struct FloatTriple
        {
            public float X, Y, Z;
        }

        private struct LargeValue
        {
            public long X, Y, Z;
        }

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.StdCall)]
        private static extern unsafe IntPair TransformPair(IntPair value, delegate* unmanaged[Stdcall]<IntPair, IntPair> callback);

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.StdCall)]
        private static extern FloatWrapper TransformFloat(FloatWrapper value);

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.StdCall)]
        private static extern LargeValue TransformLarge(LargeValue value);

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.StdCall)]
        private static extern BytePair TransformBytes(BytePair value);

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.StdCall)]
        private static extern unsafe ByteTriple TransformOdd(ByteTriple value, delegate* unmanaged[Stdcall]<ByteTriple, ByteTriple> callback);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static ByteTriple Rotate(ByteTriple value) => new ByteTriple { X = value.Y, Y = value.Z, Z = value.X };

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.StdCall)]
        private static extern MixedValue TransformMixed(MixedValue value);

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.StdCall)]
        private static extern unsafe long TransformSpilled(long a, long b, long c, long d, long e, long f, MixedValue value, double tail,
            delegate* unmanaged[Stdcall]<long, long, long, long, long, long, MixedValue, double, long> callback);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static long ReadSpilled(long a, long b, long c, long d, long e, long f, MixedValue value, double tail)
            => a + b + c + d + e + f + (long)(value.X * 2) + value.Y + (long)tail;

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.StdCall)]
        private static extern FloatTriple TransformTriple(FloatTriple value);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static IntPair Swap(IntPair value) => new IntPair { X = value.Y, Y = value.X };

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.Cdecl)]
        private static extern int PackSmallIntegers(sbyte a, byte b, short c, ushort d);

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe int CheckSmallResults(delegate* unmanaged[Cdecl]<int, sbyte> a,
            delegate* unmanaged[Cdecl]<int, byte> b, delegate* unmanaged[Cdecl]<int, short> c,
            delegate* unmanaged[Cdecl]<int, ushort> d, int value);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static sbyte ToSByte(int value) => (sbyte)value;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static byte ToByte(int value) => (byte)value;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static short ToInt16(int value) => (short)value;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static ushort ToUInt16(int value) => (ushort)value;

        // The upper bits of the arguments are dropped by a conversion just before the call, so the values are only
        // right if the call extends them.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int PassSmallIntegers(int a, int b, int c, int d) =>
            PackSmallIntegers((sbyte)a, (byte)b, (short)c, (ushort)d);

        private static unsafe void TestSmallIntegers()
        {
            ThrowIfNotEquals(15, PassSmallIntegers(0x1FE, 0x141, 0x10002, 0x12345), "Small integer arguments failed.");
            foreach (int value in new[] { 0x12345, 0x1FE80, -0x7F7F })
            {
                ThrowIfNotEquals(15, CheckSmallResults(&ToSByte, &ToByte, &ToInt16, &ToUInt16, value),
                    "Small integer results of callbacks failed.");
            }
        }

        static partial void TestNativeCallingConventions();
        static unsafe partial void TestInt128NativeAbi();
        static unsafe partial void TestWindowsCallingConventions();

        private static unsafe void TestStructAbi()
        {
            TestSmallIntegers();
            TestNativeCallingConventions();
            TestInt128NativeAbi();
            TestWindowsCallingConventions();

            IntPair pair = new IntPair { X = 5, Y = 7 };
            delegate* unmanaged[Stdcall]<IntPair, IntPair> callback = &Swap;
            IntPair swapped = callback(pair);
            ThrowIfNotEquals(true, swapped.X == 7 && swapped.Y == 5, "Struct calli failed.");
            IntPair transformed = TransformPair(pair, callback);
            ThrowIfNotEquals(true, transformed.X == 10 && transformed.Y == 6, "Struct callback failed.");

            FloatWrapper wrapper = TransformFloat(new FloatWrapper { Value = 1.5f });
            ThrowIfNotEquals(3.0f, wrapper.Value, "Struct wrapping a float failed.");

            BytePair bytes = TransformBytes(new BytePair { X = 17, Y = 241 });
            ThrowIfNotEquals(true, bytes.X == 241 && bytes.Y == 17, "Two-byte struct failed.");

            ByteTriple odd = TransformOdd(new ByteTriple { X = 17, Y = 241, Z = 129 }, &Rotate);
            ThrowIfNotEquals(true, odd.X == 241 && odd.Y == 130 && odd.Z == 17, "Three-byte struct callback failed.");

            MixedValue mixed = TransformMixed(new MixedValue { X = 4.5, Y = 12 });
            ThrowIfNotEquals(true, mixed.X == 9.0 && mixed.Y == 13, "Mixed integer and FP struct failed.");

            // Exhaust the six SysV integer registers. The mixed struct goes entirely on
            // the stack and the following scalar still gets the first FP register.
            long spilled = TransformSpilled(1, 2, 3, 4, 5, 6, mixed, 17, &ReadSpilled);
            ThrowIfNotEquals(70L, spilled, "Struct crossing the register limit failed.");

            FloatTriple triple = TransformTriple(new FloatTriple { X = 2, Y = 3, Z = 5 });
            ThrowIfNotEquals(true, triple.X == 3 && triple.Y == 5 && triple.Z == 2, "Three-float struct failed.");

            LargeValue large = new LargeValue { X = 1, Y = 2, Z = 3 };
            LargeValue result = TransformLarge(large);
            ThrowIfNotEquals(true, result.X == 6 && result.Y == 2 && result.Z == 3, "Large struct return failed.");
            ThrowIfNotEquals(1L, large.X, "Callee modified the caller's by-value argument.");
        }
    }
}
