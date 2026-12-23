// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// "RuntimeHelpers.TryEnsureSufficientExecutionStack" and "RuntimeHelpers.EnsureSufficientExecutionStack" compare the
// address of one of their locals with the end of the native stack. In a method with a finally, such locals are on
// the shadow stack, so the comparison is only right as long as the two methods are not inlined there. The project
// asks the JIT to inline as much as it can.

using System;
using System.Runtime.CompilerServices;

internal static unsafe class Program
{
    private const int BufferSize = 16 * 1024;

    private struct Buffer
    {
        public fixed byte Bytes[BufferSize];
    }

    private static int s_finallyCount;

    private static int Main()
    {
        bool success = true;

        if (!TryEnsureInFinallyMethod())
        {
            Console.WriteLine("FAILED: TryEnsureSufficientExecutionStack returned false near the start of the stack");
            success = false;
        }

        if (!EnsureInFinallyMethod())
        {
            Console.WriteLine("FAILED: EnsureSufficientExecutionStack threw near the start of the stack");
            success = false;
        }

        // The buffers are on the native stack, which ends long before the shadow stack does. Without a working check,
        // the recursion ends with a stack overflow.
        int tryEnsureDepth = RecurseWithTryEnsure(0);
        int ensureDepth = RecurseWithEnsure(0);
        Console.WriteLine($"The native stack was insufficient at depths {tryEnsureDepth} and {ensureDepth}");
        if (tryEnsureDepth < 4 || ensureDepth < 4)
        {
            Console.WriteLine("FAILED: the native stack was insufficient too early");
            success = false;
        }

        return success ? 100 : 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryEnsureInFinallyMethod()
    {
        try
        {
            return RuntimeHelpers.TryEnsureSufficientExecutionStack();
        }
        finally
        {
            s_finallyCount++;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool EnsureInFinallyMethod()
    {
        try
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return true;
        }
        catch (InsufficientExecutionStackException)
        {
            return false;
        }
        finally
        {
            s_finallyCount++;
        }
    }

    // The buffers are in methods without a finally, as they would be on the shadow stack otherwise.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseWithTryEnsure(int depth)
    {
        Buffer buffer;
        buffer.Bytes[depth % BufferSize] = 1;
        return TryEnsureAndRecurse(depth, &buffer) * buffer.Bytes[depth % BufferSize];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int TryEnsureAndRecurse(int depth, Buffer* pBuffer)
    {
        try
        {
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                return depth;
            }
            return RecurseWithTryEnsure(depth + 1) * pBuffer->Bytes[depth % BufferSize];
        }
        finally
        {
            s_finallyCount++;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseWithEnsure(int depth)
    {
        Buffer buffer;
        buffer.Bytes[depth % BufferSize] = 1;
        return EnsureAndRecurse(depth, &buffer) * buffer.Bytes[depth % BufferSize];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int EnsureAndRecurse(int depth, Buffer* pBuffer)
    {
        try
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return RecurseWithEnsure(depth + 1) * pBuffer->Bytes[depth % BufferSize];
        }
        catch (InsufficientExecutionStackException)
        {
            return depth;
        }
        finally
        {
            s_finallyCount++;
        }
    }
}
