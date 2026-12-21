// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

namespace PInvokeTests
{
    internal partial class Program
    {
        [DllImport("PInvokeNative", CallingConvention = CallingConvention.Cdecl)]
        private static extern double SumArgs(int count, __arglist);

        [DllImport("PInvokeNative", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ReadSpilledBytes(int a, int b, int c, int d, int e, int f, int g, int h,
            BytePair pair, ByteTriple triple, int tail);

        // WasmImportLinkage selects a host import on WebAssembly only. On the other targets it has no effect and the
        // method is an ordinary P/Invoke into the named library.
        [DllImport("PInvokeNative", EntryPoint = "Square"), WasmImportLinkage]
        private static extern int SquareWasmImport(int value);

        static partial void TestNativeCallingConventions()
        {
            ThrowIfNotEquals(49, SquareWasmImport(7), "P/Invoke with WasmImportLinkage failed.");

            // Both calls must use the same variadic declaration, including C's default
            // argument promotions from float to double and from narrow integers to int.
            ThrowIfNotEquals(56790.25, SumArgs(3, __arglist(3.25f, (sbyte)-2, (ushort)56789)), "C argument promotions failed.");
            ThrowIfNotEquals(-33.75, SumArgs(1, __arglist(-33.75)), "Second variadic call failed.");

            // Exhaust the eight AArch64 argument registers. Darwin packs scalar stack
            // arguments but reserves eight bytes for each of these narrow structures.
            int total = ReadSpilledBytes(1, 2, 3, 4, 5, 6, 7, 8,
                new BytePair { X = 9, Y = 10 }, new ByteTriple { X = 11, Y = 12, Z = 13 }, 14);
            ThrowIfNotEquals(105, total, "Narrow struct stack arguments failed.");
        }
    }
}
