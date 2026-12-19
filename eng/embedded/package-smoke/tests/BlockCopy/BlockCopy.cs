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

    [DllImport("__Internal", EntryPoint = "smoke_report")]
    private static extern void Report(int milliseconds, int iteration);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Copy(ref Bitmap destination, in Bitmap source) => destination = source;

    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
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
