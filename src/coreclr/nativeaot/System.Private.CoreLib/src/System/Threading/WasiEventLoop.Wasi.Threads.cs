// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Threading.Tasks;

namespace System.Threading
{
    // NAOT-LLVM: a threaded WASI build targets WASI preview 1 (wasi-threads), which has no preview 2
    // "wasi:io/poll" or "wasi:clocks/monotonic-clock" to pump an event loop with: a module importing them
    // fails to instantiate. Timers and the thread pool run on their own threads there, so the main thread
    // blocks on the main task like other multithreaded platforms, and preview 2 pollables are not supported.
    internal static class WasiEventLoop
    {
        internal static Task RegisterWasiPollableHandle(int handle, bool ownsPollable, CancellationToken cancellationToken)
        {
            throw new PlatformNotSupportedException();
        }

        internal static void RegisterWasiPollHook(object? state, Func<object?, IList<int>> beforePollHook, Action<object?> onResolveCallback, CancellationToken cancellationToken)
        {
            throw new PlatformNotSupportedException();
        }

        internal static T PollWasiEventLoopUntilResolved<T>(Task<T> mainTask)
        {
            return mainTask.GetAwaiter().GetResult();
        }

        internal static void PollWasiEventLoopUntilResolvedVoid(Task mainTask)
        {
            mainTask.GetAwaiter().GetResult();
        }
    }
}
