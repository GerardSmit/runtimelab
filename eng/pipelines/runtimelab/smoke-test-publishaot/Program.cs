// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

// An application that is set up the way docs/using-nativeaot/compiling.md describes for PublishAot on WebAssembly.
internal static class Program
{
    private static int Main()
    {
        Console.WriteLine($"Hello from {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}");
        Console.WriteLine("PASSED");
        return 100;
    }
}
