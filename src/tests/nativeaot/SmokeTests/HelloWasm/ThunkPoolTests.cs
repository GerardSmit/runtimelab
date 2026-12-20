// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// WebAssembly thunks are compiled ahead of time, in pools of a fixed size (here "IlcLlvmThunkPoolSize" = 40, more
// than the default of 32) for each thunk target. The thunks of marshalled delegates share the pool of their delegate
// type. The test uses up a pool, checks that every thunk works, that an exhausted pool throws, and that the thunks
// of collected delegates are reused.
internal static unsafe class ThunkPoolTests
{
    private const int PoolSize = 40;

    private delegate int Callback(int value);

    private sealed class Adder(int addend)
    {
        public int Add(int value) => value + addend;
    }

    private static int Main()
    {
        int result = ExhaustPool();
        if (result != 0)
            return result;

        // Releasing the delegates frees their thunks.
        ForceCollection();

        for (int round = 0; round < 3; round++)
        {
            result = AllocateAndCall(PoolSize);
            if (result != 0)
                return result;
            ForceCollection();
        }

        Console.WriteLine("Thunk pool tests passed.");
        return 100;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ExhaustPool()
    {
        List<Callback> delegates = new List<Callback>();
        HashSet<IntPtr> pointers = new HashSet<IntPtr>();

        for (int i = 0; i < PoolSize; i++)
        {
            Callback callback = new Adder(i).Add;
            delegates.Add(callback);
            if (!pointers.Add(Marshal.GetFunctionPointerForDelegate(callback)))
                return Fail($"Thunk {i} is not distinct.");
        }

        // Each thunk passes its own context to its target.
        for (int i = 0; i < PoolSize; i++)
        {
            int result = ((delegate* unmanaged<int, int>)Marshal.GetFunctionPointerForDelegate(delegates[i]))(1000);
            if (result != 1000 + i)
                return Fail($"Thunk {i} returned {result}.");
        }

        // The pool is exhausted.
        try
        {
            Marshal.GetFunctionPointerForDelegate(new Callback(new Adder(-1).Add));
            return Fail("The exhausted pool did not throw.");
        }
        catch (OutOfMemoryException)
        {
        }

        GC.KeepAlive(delegates);
        return 0;
    }

    // Uses all the thunks of the pool again.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AllocateAndCall(int count)
    {
        Callback[] callbacks = new Callback[count];
        for (int i = 0; i < count; i++)
        {
            callbacks[i] = new Adder(i * 2).Add;
            IntPtr pointer;
            try
            {
                pointer = Marshal.GetFunctionPointerForDelegate(callbacks[i]);
            }
            catch (OutOfMemoryException)
            {
                return Fail($"The freed thunks were not reused (failed at {i}).");
            }

            int result = ((delegate* unmanaged<int, int>)pointer)(7);
            if (result != 7 + i * 2)
                return Fail($"Reused thunk {i} returned {result}.");
        }
        GC.KeepAlive(callbacks);
        return 0;
    }

    private static void ForceCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static int Fail(string message)
    {
        Console.WriteLine("FAIL: " + message);
        return -1;
    }
}
