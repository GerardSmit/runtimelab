// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace System.Threading
{
    // Blocking waits of the browser's main thread on the multithreaded runtime ("WasmEnableThreads"), with JSPI.
    //
    // The browser creates and loads the web workers of new threads from the event loop of its main thread. Without
    // JSPI, a wait of the main thread is a busy loop which never returns to the event loop, so a thread that the main
    // thread waits for may never get a worker. With JSPI, a wait of the main thread suspends the WebAssembly stack until
    // a signal or the timeout ("Atomics.waitAsync"), and the event loop runs in the meantime.
    //
    // Every blocking wait of the managed runtime ends in a LowLevelMonitor: the wait subsystem behind wait handles,
    // Monitor.Wait, contended locks, Thread.Join and Thread.Sleep waits on the monitor of the thread, and LowLevelLock
    // and LowLevelLifoSemaphore wait on the monitor of a LowLevelThreadBlocker. On the main thread, a wait of a monitor
    // releases its mutex, suspends until a thread signals the monitor, and acquires the mutex again. The callers check
    // their condition again after a wait, as after a spurious wakeup of a condition variable.
    //
    // Only the "main" export, which Emscripten calls through "WebAssembly.promising", can suspend: the waits suspend
    // from the start of managed Main to the end of the shutdown that follows it. Other waits of the main thread, such
    // as in callbacks after Main returned, wait as before.
    //
    // While the stack is suspended, the event loop may call into the runtime on top of it, such as a callback into an
    // export of the application. That code runs on the same thread as the suspended code:
    // - It cannot suspend in turn: it doesn't run in a promising export, and Emscripten doesn't keep a stack pointer
    //   per suspension. A low-level lock waits as before, but a wait of the wait subsystem throws, since the wait state
    //   of the thread belongs to the suspended wait.
    // - The suspended code may hold locks, which the same thread owns, so entering one would succeed as a recursive
    //   acquisition and break the mutual exclusion. Entering a lock recursively throws instead.
    //
    // The suspended main thread is in the preemptive GC mode, as in any other P/Invoke: a garbage collection doesn't
    // wait for it, and scans its shadow stack up to the transition frame of the wait.
    internal static unsafe partial class WasmJspi
    {
        // Whether the main thread is suspended in a wait. Only the main thread reads or writes it.
        private static bool s_isSuspended;

        // The native handle of the monitor whose wait suspends the main thread, or zero.
        private static IntPtr s_suspendedMonitor;

        // The address that the suspended main thread waits on, which the signalers of the monitor increment.
        private static int* s_pWakeCount;

        // Whether a blocking wait of the current thread suspends the stack.
        internal static bool CanSuspend => IsSupported && t_isInMain && !s_isSuspended;

        // Whether the current code runs on top of the suspended main thread.
        private static bool IsReentered => IsSupported && s_isSuspended && t_isInMain;

        // Waits for a signal of the monitor, whose mutex the current thread holds, by suspending the stack. Like a wait
        // of a condition variable, it may also return without a signal. Returns false when the timeout elapsed.
        internal static bool WaitForMonitor(IntPtr monitor, int timeoutMilliseconds)
        {
            Debug.Assert(CanSuspend);

            int* pWakeCount = s_pWakeCount;
            if (pWakeCount == null)
            {
                pWakeCount = (int*)NativeMemory.AllocZeroed(sizeof(int));
                s_pWakeCount = pWakeCount;
            }

            // A signaler holds the mutex of the monitor, so a signal after the mutex is released below finds the monitor
            // here, and changes the count from the value read before.
            int wakeCount = Volatile.Read(ref *pWakeCount);
            Volatile.Write(ref s_suspendedMonitor, monitor);
            Interop.Sys.LowLevelMonitor_Release(monitor);

            s_isSuspended = true;
            bool signaled = WaitOnAddress(pWakeCount, wakeCount, timeoutMilliseconds) != 0;
            s_isSuspended = false;

            Volatile.Write(ref s_suspendedMonitor, IntPtr.Zero);
            Interop.Sys.LowLevelMonitor_Acquire(monitor);
            return signaled;
        }

        // Called by a signaler of the monitor, which holds its mutex: wakes the main thread if it waits for the monitor.
        internal static void OnMonitorSignaled(IntPtr monitor)
        {
            if (Volatile.Read(ref s_suspendedMonitor) == monitor)
            {
                int* pWakeCount = s_pWakeCount;
                Interlocked.Increment(ref *pWakeCount);
                WakeAddress(pWakeCount, int.MaxValue);
            }
        }

        // Called before a wait of the wait subsystem uses the wait state of the current thread.
        internal static void ThrowIfWaitIsReentered()
        {
            if (IsReentered)
            {
                // Not a resource string: the switch is specific to this runtime.
                throw new PlatformNotSupportedException("A blocking wait cannot start on the browser's main thread while another one waits for the event loop.");
            }
        }

        // Called when the current thread enters a lock that it owns already.
        internal static void ThrowIfLockIsReentered()
        {
            if (IsReentered)
            {
                throw new LockRecursionException(LockReenteredMessage);
            }
        }

        // An asynchronous import of "NaotJspi.lib.js": waits until the value at the address is no longer the expected
        // one or a wake, like "Atomics.waitAsync". Returns zero when the timeout elapsed.
        [LibraryImport("*", EntryPoint = "NaotJspi_WaitOnAddress")]
        private static partial int WaitOnAddress(int* address, int expectedValue, int timeoutMilliseconds);

        // Also wakes an "Atomics.waitAsync" on the address.
        [LibraryImport("*", EntryPoint = "emscripten_futex_wake")]
        [SuppressGCTransition]
        private static partial int WakeAddress(int* address, int count);
    }
}
