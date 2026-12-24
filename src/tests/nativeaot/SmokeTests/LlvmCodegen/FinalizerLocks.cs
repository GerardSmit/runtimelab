// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Without a finalizer thread, finalizers run during an allocation of other code. The wait subsystem allocates while it
// holds its lock, and the finalizer of a wait handle needs the same lock. The name of a mutex is combined with a prefix
// under that lock, so with long names most of the collections of this test start there.

using System;
using System.Runtime.CompilerServices;
using System.Threading;

internal static class Program
{
    private const int Iterations = 2000;
    private const int NameLength = 20_000;

    private static int s_finalized;

    private static int Main()
    {
        for (int i = 0; i < Iterations; i++)
        {
            CreateGarbage();
            CreateNamedMutex(i);
        }

        // The finalizers have to run during the loop, not only at the wait below.
        int collections = GC.CollectionCount(0);
        int finalized = Volatile.Read(ref s_finalized);
        Console.WriteLine($"{collections} collections, {finalized} of {Iterations} objects finalized by allocations");
        bool success = collections > 0 && finalized > 0;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        finalized = Volatile.Read(ref s_finalized);
        Console.WriteLine($"{finalized} objects finalized in total");
        success &= finalized >= Iterations - 10;

        // The lock still works, and the names of the finalized mutexes are free again.
        using var mutex = new Mutex(true, GetName(0), new NamedWaitHandleOptions { CurrentUserOnly = true }, out bool createdNew);
        success &= createdNew;
        mutex.ReleaseMutex();

        Console.WriteLine(success ? "PASSED" : "FAILED");
        return success ? 100 : 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateGarbage()
    {
        _ = new ManualResetEvent(false);
        _ = new Finalizable();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateNamedMutex(int number)
    {
        _ = new Mutex(false, GetName(number), new NamedWaitHandleOptions { CurrentUserOnly = true });
    }

    private static string GetName(int number) => number.ToString().PadLeft(NameLength, 'x');

    private sealed class Finalizable
    {
        ~Finalizable() => s_finalized++;
    }
}
