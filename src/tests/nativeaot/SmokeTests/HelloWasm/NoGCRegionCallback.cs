// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

// The single-threaded runtime runs the finalizers itself. It must also run the work items that the GC queues for
// the finalizer, such as the callback of a no-GC region. The GC calls that return a status must not trap.
internal static class NoGCRegionCallback
{
    private static int Main()
    {
        bool called = false;
        if (!GC.TryStartNoGCRegion(3 * 1024 * 1024))
            return -1;
        GC.RegisterNoGCRegionCallback(1024 * 1024, () => called = true);
        var arrays = new byte[2048][];
        for (int i = 0; i < arrays.Length; i++)
            arrays[i] = new byte[1024];
        try
        {
            GC.EndNoGCRegion();
        }
        catch (InvalidOperationException)
        {
            // Allocating past the callback threshold may end the region.
        }
        GC.WaitForPendingFinalizers();
        GC.KeepAlive(arrays);
        Console.WriteLine($"No-GC region callback called: {called}");

        // Without a hard limit, refreshing the limits succeeds.
        GC.RefreshMemoryLimit();
        return called ? 100 : -1;
    }
}
