// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;

// Overflowing the shadow stack (deep recursion) or the native stack (a large stackalloc) must fail fast with a
// stack overflow message instead of corrupting memory. The test script runs this program with "recurse" and
// "stackalloc" and checks the message and exit code. Without arguments, it checks that the stacks can be used
// up to near their limits and that "RuntimeHelpers.TryEnsureSufficientExecutionStack" reports the end of the
// shadow stack before it overflows.
internal static unsafe class Program
{
    private const int Pass = 100;
    private const int Fail = -1;

    // The default stack size (IlcWasmStackSize) is 1 MB, for both stacks.
    private const int StackSize = 1024 * 1024;

    private static int s_maxDepth;

    private static int Main(string[] args)
    {
        if (args.Length != 0)
        {
            switch (args[0])
            {
                case "recurse":
                    Console.WriteLine("Recursing until the shadow stack overflows");
                    Recurse(0);
                    break;
                case "stackalloc":
                    Console.WriteLine("Allocating more than the native stack with stackalloc");
                    StackAlloc(2 * StackSize);
                    break;
                default:
                    Console.WriteLine($"Unknown mode: {args[0]}");
                    return Fail;
            }

            Console.WriteLine("FAILED: the stack did not overflow");
            return Fail;
        }

        bool success = true;

        // A large stackalloc that fits must still work.
        if (StackAlloc(StackSize / 2) != 0)
        {
            Console.WriteLine("FAILED: StackAlloc");
            success = false;
        }

        // Each level of the recursion uses a bit more than 1 KB of shadow stack, so the shadow stack can hold a
        // bit less than 1024 levels, minus the 64 KB that are left free. Only the shadow stack runs out: the
        // levels hardly use the native stack, and few enough levels fit in the stack of the WASM engine.
        int depth = RecurseWhileSufficientStack(0);
        Console.WriteLine($"TryEnsureSufficientExecutionStack returned false at depth {depth}");
        if (depth < 512 || depth > 1024)
        {
            Console.WriteLine("FAILED: TryEnsureSufficientExecutionStack");
            success = false;
        }

        return success ? Pass : Fail;
    }

    [InlineArray(256)]
    private struct References
    {
        private object? _element;
    }

    // The references are live across the recursive call, so they are on the shadow stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int depth)
    {
        References references = default;
        object boxedDepth = depth;
        for (int i = 0; i < 256; i++)
        {
            references[i] = boxedDepth;
        }

        s_maxDepth = depth;
        int result = Recurse(depth + 1);

        for (int i = 0; i < 256; i++)
        {
            result += (int)references[i]!;
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseWhileSufficientStack(int depth)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return depth;
        }

        References references = default;
        object boxedDepth = depth;
        for (int i = 0; i < 256; i++)
        {
            references[i] = boxedDepth;
        }

        int result = RecurseWhileSufficientStack(depth + 1);

        GC.KeepAlive(references[depth % 256]);
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StackAlloc(int size)
    {
        byte* buffer = stackalloc byte[size];
        buffer[0] = 1;
        buffer[size - 1] = 1;
        return Consume(buffer, size);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Consume(byte* buffer, int size) => buffer[0] + buffer[size - 1] - 2;
}
