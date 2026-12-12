// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace System.Runtime.CompilerServices
{
    // Like other extensible calling conventions, this marker is identified by name.
    internal sealed class CallConvVectorcall { }
}

namespace PInvokeTests
{
    internal partial class Program
    {
        [DllImport("PInvokeNative")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvVectorcall)])]
        private static extern FloatTriple TransformVectorCall(FloatTriple first, FloatTriple second, float tail);

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.FastCall)]
        private static extern int FastMultiplyAdd(int x, int y, int z);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
        private static unsafe int ThisCallAdd(int* instance, int addend) => *instance + addend;

        static unsafe partial void TestWindowsCallingConventions()
        {
            // The final scalar reserves an XMM register. Only one of the two
            // three-float aggregates fits in the five remaining registers.
            FloatTriple first = new FloatTriple { X = 3, Y = 4, Z = 5 };
            FloatTriple second = new FloatTriple { X = 12, Y = 4, Z = 7.25f };
            FloatTriple result = TransformVectorCall(first, second, 5);
            ThrowIfNotEquals(true, result.X == 15 && result.Y == 8 && result.Z == 17.25f, "Vectorcall spill failed.");
            ThrowIfNotEquals(60, FastMultiplyAdd(7, 8, 4), "Fastcall failed.");
            int instance = 28;
            delegate* unmanaged[Thiscall]<int*, int, int> add = &ThisCallAdd;
            ThrowIfNotEquals(42, add(&instance, 14), "Thiscall callback failed.");
        }
    }
}
