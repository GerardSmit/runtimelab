// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
#if !FEATURE_WASM_MANAGED_THREADS
using System.Threading.Tasks;
#endif

namespace System.Threading
{
    // Blocking waits on the browser's main thread, with WebAssembly JavaScript Promise Integration (JSPI). A wait
    // suspends the WebAssembly stack and returns to the browser's event loop, which runs what completes the wait.
    //
    // On the single-threaded runtime, a wait gives turns of the event loop, which runs the timers, the thread pool work
    // items and the promise callbacks that complete the awaited task. Without JSPI ("WasmEnableJspi"), a blocking wait
    // on an incomplete task throws, as there is no other thread to complete it.
    //
    // On the multithreaded runtime, see WasmJspi.Browser.Threads.cs.
    //
    // While the stack is suspended, the event loop calls into the runtime on top of it. Those calls return before the
    // suspended stack resumes, but they may not wait themselves: a second suspended stack would resume in the wrong
    // order, so a nested wait throws. They also may not enter a lock that the thread owns already, which the suspended
    // code may hold.
    internal static partial class WasmJspi
    {
        [FeatureSwitchDefinition("System.Threading.WasmJspi.IsSupported")]
        internal static bool IsSupported => AppContext.TryGetSwitch("System.Threading.WasmJspi.IsSupported", out bool isSupported) && isSupported;

        // Whether the current thread is the browser's main thread and runs managed Main, so that a wait can suspend:
        // only the entry point of the application is a promising export. Code that runs from a callback of JavaScript,
        // such as a timer or a JSExport, can't suspend.
        [ThreadStatic]
        private static bool t_isInMain;

        // Called on the main thread before managed Main starts and after it ends. The entry point of an application
        // that the JS runtime starts ("DotNetJsApi") calls them around its Main.
        internal static void OnMainStarting() => t_isInMain = true;
        internal static void OnMainEnded() => t_isInMain = false;

#if !FEATURE_WASM_MANAGED_THREADS
        private static bool s_waiting;

        // Whether a blocking wait of the current thread suspends the stack.
        internal static bool CanSuspend => IsSupported && t_isInMain;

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

        // Called when the current thread enters a lock that it owns already.
        internal static void ThrowIfLockIsReentered()
        {
            if (IsSupported && s_waiting)
            {
                throw new LockRecursionException(LockReenteredMessage);
            }
        }
#endif

        // Code that the event loop runs while the stack is suspended runs on the same thread, so it would enter a lock
        // that the suspended code holds as a recursive acquisition, which breaks the mutual exclusion.
        private const string LockReenteredMessage = "A lock cannot be entered recursively on the browser's main thread while it waits for the event loop, since the waiting code may hold it.";

        // An asynchronous import of the JS library linked with "WasmEnableJspi" ("NaotJspi.lib.js"), which JSPI
        // suspends on until the promise it returns settles.
        [LibraryImport("*", EntryPoint = "NaotJspi_YieldToEventLoop")]
        internal static partial void YieldToEventLoop();
    }
}
