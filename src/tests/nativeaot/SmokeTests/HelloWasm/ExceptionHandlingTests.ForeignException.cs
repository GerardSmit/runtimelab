// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// A managed catch handler that is reached by an exception that was not thrown by managed code (a "foreign"
// exception) is not supported and must fail fast. The test script runs this program with "throw" and checks
// the exit code. Without arguments, it only checks that managed exceptions keep working.
internal static unsafe class Program
{
    private const int Pass = 100;
    private const int Fail = -1;

    // Throws a native exception: the runtime function that initiates the second pass of managed dispatch.
    // The (ignored) argument is the shadow stack that the runtime function expects.
    [DllImport("*", EntryPoint = "RhpThrowNativeException")]
    private static extern void ThrowNativeException(nint shadowStack);

    private static int Main(string[] args)
    {
        if (args.Length != 0 && args[0] == "throw")
        {
            Console.WriteLine("Throwing a foreign exception");
            try
            {
                ThrowNativeException(0);
            }
            catch
            {
                Console.WriteLine("Failed: the foreign exception was caught");
            }

            return Pass;
        }

        try
        {
            ThrowInvalidOperationException();
        }
        catch (InvalidOperationException)
        {
            return Pass;
        }

        return Fail;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidOperationException() => throw new InvalidOperationException();
}
