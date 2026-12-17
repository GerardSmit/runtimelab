// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Runtime.InteropServices;

namespace EmbeddedSmoke
{
    // Entry points of the smoke tests for the embedded platforms. A host calls Run once its runtime is initialized, and
    // gets 0 if every test passed. See README.md.
    public static class Program
    {
        private static readonly (string Name, Func<string?> Test)[] s_tests =
        {
            ("SIMD", Simd.Run),
            ("Object headers", ObjectHeaders.Run),
            ("Threads", Threads.Run),
            ("Monitor", Waits.Run),
            ("Barrier", Barrier.Run),
        };

        [UnmanagedCallersOnly(EntryPoint = "embedded_smoke_run")]
        public static int Run() => RunAll();

        public static int RunAll()
        {
            int failures = 0;
            foreach ((string name, Func<string?> test) in s_tests)
            {
                string? failure;
                try
                {
                    failure = test();
                }
                catch (Exception e)
                {
                    failure = e.ToString();
                }

                Console.WriteLine(failure == null ? $"PASS {name}" : $"FAIL {name}: {failure}");
                if (failure != null)
                {
                    failures++;
                }
            }

            return failures;
        }

        public static int Main() => RunAll();
    }
}
