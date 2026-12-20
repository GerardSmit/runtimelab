// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Exercise a packed copy the size of the JSON encoder's BMP bitmap.
internal static class BlockCopy
{
    [InlineArray(2048)]
    private struct Bitmap
    {
        private uint _first;
    }

    private struct Words
    {
        public int A, B, C, D;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Packed
    {
        public byte Tag;
        public Words Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Store(ref Words destination, Words value) => destination = value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Forward(ref Words destination, Packed source) => Store(ref destination, source.Value);

    [DllImport("__Internal", EntryPoint = "smoke_report")]
    private static extern void Report(int milliseconds, int iteration);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Copy(ref Bitmap destination, in Bitmap source) => destination = source;

    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
        // The last use of a by-value argument can normally be forwarded. Its nested
        // field starts at offset one and needs an aligned copy for the next callee.
        Packed packed = new Packed { Tag = 1, Value = new Words { A = 17, B = 33, C = 65, D = 129 } };
        Words result = default;
        Forward(ref result, packed);
        if (result.A != 17 || result.B != 33 || result.C != 65 || result.D != 129)
            return 4;

        int size = Unsafe.SizeOf<Bitmap>();
        byte[] bytes = new byte[2 * size + 2];
        ref Bitmap left = ref Unsafe.As<byte, Bitmap>(ref bytes[1]);
        ref Bitmap right = ref Unsafe.As<byte, Bitmap>(ref bytes[2]);
        ref Bitmap other = ref Unsafe.As<byte, Bitmap>(ref bytes[size + 1]);

        for (int i = 0; i < size; i++)
            bytes[i + 1] = (byte)i;
        Copy(ref right, in left);
        for (int i = 0; i < size; i++)
            if (bytes[i + 2] != (byte)i)
                return 1;
        Copy(ref left, in right);
        Copy(ref left, in left);
        for (int i = 0; i < size; i++)
            if (bytes[i + 1] != (byte)i)
                return 2;

        for (int iteration = 1; iteration <= 3; iteration++)
        {
            long start = Environment.TickCount64;
            for (int i = 0; i < 512; i++)
                Copy(ref other, in left);
            long elapsed = Environment.TickCount64 - start;
            for (int i = 0; i < size; i++)
                if (bytes[i + size + 1] != (byte)i)
                    return 3;
            Report((int)elapsed, iteration);
        }
        return 100;
    }
}
