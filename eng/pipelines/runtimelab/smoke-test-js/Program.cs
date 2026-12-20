// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Threading;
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
        if (commandLineArgs.Length != 3 || commandLineArgs[0] != "JsSmoke-Test.dll" || commandLineArgs[2] != "B")
        {
            return 15;
        }

        // The library is also called from JS, see "main.mjs".
        if (Library.LibraryExports.Describe(1) != "library 1")
        {
            return 18;
        }

        // The data is loaded from a file, not linked in. "fr-FR" is in all of the files, "ja-JP" only in the full one.
        if (new CultureInfo("fr-FR").NumberFormat.NumberDecimalSeparator != ",")
        {
            return 16;
        }
#if FULL_ICU
        if (new CultureInfo("ja-JP").DateTimeFormat.GetMonthName(1) != "1月")
        {
            return 17;
        }
#endif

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

        // The finalizers run when the JS event loop calls back, not on a thread of their own: this waits for them.
        [JSExport]
        internal static async Task<int> FinalizedObjects()
        {
            const int Count = 10;
            AllocateFinalizable(Count);
            for (int attempt = 0; attempt < 100 && Volatile.Read(ref Finalizable.Finalized) < Count; attempt++)
            {
                GC.Collect();
                await Task.Delay(20);
            }

            return Volatile.Read(ref Finalizable.Finalized);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AllocateFinalizable(int count)
        {
            for (int i = 0; i < count; i++)
            {
                _ = new Finalizable();
            }
        }

        private sealed class Finalizable
        {
            internal static int Finalized;

            ~Finalizable() => Interlocked.Increment(ref Finalized);
        }
    }
}
