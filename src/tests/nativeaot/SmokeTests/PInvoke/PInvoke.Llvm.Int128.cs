// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.InteropServices;

namespace PInvokeTests
{
    internal partial class Program
    {
        [DllImport("PInvokeNative", CallingConvention = CallingConvention.Cdecl)]
        private static extern Int128 Int128MulAdd(Int128 a, int b, Int128 c);

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe Int128 CallInt128Callback(delegate* unmanaged[Cdecl]<int, Int128, double, UInt128, Int128> callback, Int128 a);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static Int128 Int128Callback(int a, Int128 b, double c, UInt128 d) => a + b + (Int128)(long)(c * 2) + (Int128)d;

        // With "LlvmInt128ByValue" (PInvoke.csproj), Int128 follows the C ABI of "__int128": 16-byte aligned,
        // two registers on the 64-bit targets and four stack-aligned slots on 32-bit ones.
        static unsafe partial void TestInt128NativeAbi()
        {
            Int128 big = new Int128(0x0123456789ABCDEF, 0xFEDCBA9876543210);
            ThrowIfNotEquals(true, Int128MulAdd(big, 3, -5) == big * 3 - 5, "Int128 by value failed.");
            ThrowIfNotEquals(true,
                CallInt128Callback(&Int128Callback, big) == 7 + big + 5 + (Int128)((UInt128)big << 1),
                "Int128 through a callback failed.");
        }
    }
}
