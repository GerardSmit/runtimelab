// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Threading.Tasks;

[assembly: SupportedOSPlatform("browser")]

namespace SmokeTest;

// The JS interop part of the test of the published NativeAOT-LLVM packages. The application is started
// by the JS runtime of the packages, imports a function from JS and exports functions to it: see "main.mjs".
internal static partial class Program
{
    private const int Pass = 100;

    private static int Main(string[] args)
    {
        Console.WriteLine($"Hello from the JS host, arguments: {string.Join(", ", args)}");

        if (args.Length != 2 || args[0] != "A" || args[1] != "B")
        {
            return 11;
        }

        if (Interop.Add(40, 2) != 42)
        {
            return 12;
        }

        // The command line also has the entry assembly, as the JS runtime names it.
        string[] commandLineArgs = Environment.GetCommandLineArgs();
        if (commandLineArgs.Length != 3 || commandLineArgs[0] != "JsSmokeTest.dll" || commandLineArgs[2] != "B")
        {
            return 15;
        }

        return Pass;
    }

    internal static partial class Interop
    {
        [JSImport("interop.add", "main.mjs")]
        internal static partial int Add(int a, int b);

        [JSExport]
        internal static string Greet(string name) => $"Hello, {name}!";

        [JSExport]
        internal static async Task<int> SquareLater(int value)
        {
            await Task.Delay(10);
            return value * value;
        }
    }
}
