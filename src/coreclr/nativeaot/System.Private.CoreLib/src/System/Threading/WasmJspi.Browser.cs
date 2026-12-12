// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace System.Threading
{
    // Blocking waits on the single-threaded browser runtime, with WebAssembly JavaScript Promise Integration (JSPI).
    // A wait suspends the WebAssembly stack and returns to the browser's event loop until the next turn, which runs
    // the timers, the thread pool work items and the promise callbacks that complete the awaited task. Without JSPI
    // ("WasmEnableJspi"), a blocking wait on an incomplete task throws, as there is no other thread to complete it.
    //
    // While the stack is suspended, the event loop calls into the runtime on top of it. Those calls return before the
    // suspended stack resumes, but they may not wait themselves: a second suspended stack would resume in the wrong
    // order, so a nested wait throws.
    internal static partial class WasmJspi
    {
        [FeatureSwitchDefinition("System.Threading.WasmJspi.IsSupported")]
        internal static bool IsSupported => AppContext.TryGetSwitch("System.Threading.WasmJspi.IsSupported", out bool isSupported) && isSupported;

        private static bool s_waiting;

        // Waits for the task by giving turns of the event loop; returns false when the timeout elapses first.
        internal static bool Wait(Task task, int millisecondsTimeout, CancellationToken cancellationToken)
        {
            if (s_waiting)
            {
                // Not a resource string: the switch is specific to this runtime.
                throw new PlatformNotSupportedException("A blocking wait cannot start while another one waits for the event loop.");
            }

            s_waiting = true;
            try
            {
                long start = Environment.TickCount64;
                while (!task.IsCompleted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (millisecondsTimeout != Timeout.Infinite && Environment.TickCount64 - start >= millisecondsTimeout)
                    {
                        return false;
                    }
                    YieldToEventLoop();
                }
                return true;
            }
            finally
            {
                s_waiting = false;
            }
        }

        // An asynchronous import of the JS library linked with "WasmEnableJspi" ("NaotJspi.lib.js"), which JSPI
        // suspends on until the promise it returns settles.
        [LibraryImport("*", EntryPoint = "NaotJspi_YieldToEventLoop")]
        private static partial void YieldToEventLoop();
    }
}
