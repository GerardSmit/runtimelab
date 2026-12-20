// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Threading.Tasks;

[assembly: SupportedOSPlatform("browser")]

namespace SmokeTest;

// An application that the JS runtime starts ("DotNetJsApi") and that blocks in Main with "WasmEnableJspi": the entry
// point is a promise, which the loader awaits. See "main.mjs".
internal static partial class Program
{
    private const int Pass = 100;

    private static int Main()
    {
        // A timer, which the event loop fires.
        Stopwatch watch = Stopwatch.StartNew();
        Task.Delay(20).Wait();
        if (watch.ElapsedMilliseconds < 15)
        {
            return 11;
        }

        // A thread pool work item and an import of JS, which Main calls while it runs.
        if (Task.Run(() => 6 * 7).Result != 42 || Interop.Add(40, 2) != 42)
        {
            return 12;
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

        // The exports of JS are synchronous: only the entry point can suspend.
        [JSExport]
        internal static bool BlockingWaitThrows()
        {
            try
            {
                Task.Delay(10).Wait();
                return false;
            }
            catch (PlatformNotSupportedException)
            {
                return true;
            }
        }
    }
}
