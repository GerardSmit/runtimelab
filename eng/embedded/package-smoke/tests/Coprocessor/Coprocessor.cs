// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

internal static unsafe class Coprocessor
{
    // One fixed-size block per invocation. The native dispatcher owns the loop,
    // lifetime of the buffers and any cache maintenance at the IPC boundary.
    public static void Mix(short* left, short* right, short* output)
    {
        output[0] = (short)((left[0] + right[0]) >> 1);
        output[1] = (short)((left[1] + right[1]) >> 1);
        output[2] = (short)((left[2] + right[2]) >> 1);
        output[3] = (short)((left[3] + right[3]) >> 1);
    }
}
