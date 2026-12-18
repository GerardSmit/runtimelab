// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Build each workload separately so unreachable tests do not become roots.
internal static class Footprint
{
    [DllImport("__Internal", EntryPoint = "smoke_report")]
    private static extern void Report(int code, int value);

#if GRAPHICS
    [DllImport("__Internal", EntryPoint = "footprint_pixel")]
    private static extern int Pixel(int x, int y);
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Work()
    {
#if HELLO
        Console.WriteLine("Hello World");
#elif CALCULATOR
        double value = 0;
        for (int i = 0; i < 8192; i++)
            value += Math.Sqrt(i + 1);
        if ((int)value != 494348) return 1;
#elif COLLECTIONS
        var ints = new List<int>();
        var floats = new List<float>();
        var pairs = new List<Vector2>();
        var triples = new List<Vector3>();
        var points = new List<(int, int)>();
        for (int i = 0; i < 1024; i++)
        {
            ints.Add(i);
            floats.Add(i);
            pairs.Add(new Vector2(i, i));
            triples.Add(new Vector3(i));
            points.Add((i, i));
        }
        if (ints[10] + floats[11] + pairs[12].X + triples[13].Z + points[14].Item2 != 60) return 2;
#elif EXCEPTIONS
        int caught = 0;
        for (int i = 0; i < 128; i++)
        {
            try { throw new ArgumentException(); }
            catch (ArgumentException) { caught++; }
        }
        if (caught != 128) return 3;
#elif GRAPHICS
        for (int i = 0; i < 8192; i++)
            if (Pixel(i % 320, i % 240) != i % 320 + i % 240) return 4;
#elif ALLOCATION
        for (int i = 0; i < 4096; i++)
        {
            byte[] data = new byte[4096];
            data[i] = (byte)i;
            GC.KeepAlive(data);
        }
#elif !EMPTY
#error Unknown workload
#endif
        return 100;
    }

    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
#if MEASURE
        Report(10, (int)GC.GetTotalMemory(false));
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long pause = GC.GetTotalPauseDuration().Ticks;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        int start = Environment.TickCount;
        int result = Work();
        Report(11, unchecked(Environment.TickCount - start));
        Report(12, (int)(GC.GetAllocatedBytesForCurrentThread() - allocated));
        Report(13, (int)((GC.GetTotalPauseDuration().Ticks - pause) / 10));
        Report(14, GC.CollectionCount(0) - g0);
        Report(15, GC.CollectionCount(1) - g1);
        Report(16, GC.CollectionCount(2) - g2);
        GC.Collect();
        Report(17, (int)GC.GetTotalMemory(false));
        return result;
#else
        return Work();
#endif
    }
}
