// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace EmbeddedSmoke;

internal static class Motion
{
    // Fixed-point simulation with no allocation, floating point or native imports.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int Advance(int seed, int count)
    {
        int x = seed, y = 0, vx = 7, vy = 11;
        for (int i = 0; i < count; i++)
        {
            x += vx;
            y += vy;
            if ((uint)x >= 256)
                vx = -vx;
            if ((uint)y >= 192)
                vy = -vy;
            seed = unchecked(seed * 31 + (x ^ (y << 8)));
        }
        return seed;
    }

    // Cross the ARM/Thumb boundary in both directions in the 3DS Minimal profile.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ThumbCaller(int seed) => Advance(seed, 1);

    internal static int ArmCaller(float seed) => ThumbCaller((int)seed);

    // Ordinary managed volatile reads still require acquire semantics.
    internal static int ReadPublished(ref int value) => System.Threading.Volatile.Read(ref value);
}
