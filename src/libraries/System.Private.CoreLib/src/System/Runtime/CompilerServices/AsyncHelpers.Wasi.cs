// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.CompilerServices
{
    public static partial class AsyncHelpers
    {
        // On WASI the process's main thread is the event-loop pump.
        // Route the compiler-generated async entry point through it
        // instead of AsyncHelpers.NonBrowser.cs's GetAwaiter().GetResult(),
        // whose blocking wait throws PNSE on !IsMultithreadingSupported.
        // The poll helper pumps the loop to completion and then propagates the
        // result with await semantics via GetAwaiter().GetResult().

        /// <summary>
        /// This method is intended to be used by a compiler-generated async entry point.
        /// </summary>
        /// <param name="task">The result from the main entry point to await.</param>
        [StackTraceHidden]
#if NATIVEAOT
        [MethodImpl(MethodImplOptions.AggressiveInlining)] // NAOT-LLVM: as without the preview 3 code below, which preview 2 removes.
#endif
        public static void HandleAsyncEntryPoint(Task task)
        {
#if NATIVEAOT && !FEATURE_WASM_MANAGED_THREADS
            // NAOT-LLVM: preview 3 has its own event loop.
            if (WasiAsyncEventLoop.IsSupported)
            {
                WasiAsyncEventLoop.RunUntilCompleted(task);
                return;
            }
#endif
            WasiEventLoop.PollWasiEventLoopUntilResolvedVoid(task);
        }

        /// <summary>
        /// This method is intended to be used by a compiler-generated async entry point.
        /// </summary>
        /// <param name="task">The result from the main entry point to await.</param>
        [StackTraceHidden]
#if NATIVEAOT
        [MethodImpl(MethodImplOptions.AggressiveInlining)] // NAOT-LLVM: as without the preview 3 code below, which preview 2 removes.
#endif
        public static int HandleAsyncEntryPoint(Task<int> task)
        {
#if NATIVEAOT && !FEATURE_WASM_MANAGED_THREADS
            // NAOT-LLVM: preview 3 has its own event loop.
            if (WasiAsyncEventLoop.IsSupported)
            {
                return WasiAsyncEventLoop.RunUntilCompleted(task);
            }
#endif
            return WasiEventLoop.PollWasiEventLoopUntilResolved(task);
        }
    }
}
