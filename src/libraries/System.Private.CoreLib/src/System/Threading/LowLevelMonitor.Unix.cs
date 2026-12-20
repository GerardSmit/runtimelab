// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace System.Threading
{
    internal partial struct LowLevelMonitor
    {
        private IntPtr _nativeMonitor;

        public void Initialize()
        {
            _nativeMonitor = Interop.Sys.LowLevelMonitor_Create();
            if (_nativeMonitor == IntPtr.Zero)
            {
                throw new OutOfMemoryException();
            }
        }

        private void DisposeCore()
        {
            if (_nativeMonitor == IntPtr.Zero)
            {
                return;
            }

            Interop.Sys.LowLevelMonitor_Destroy(_nativeMonitor);
            _nativeMonitor = IntPtr.Zero;
        }

        private void AcquireCore()
        {
            Interop.Sys.LowLevelMonitor_Acquire(_nativeMonitor);
        }

        private void ReleaseCore()
        {
            Interop.Sys.LowLevelMonitor_Release(_nativeMonitor);
        }

        private void WaitCore()
        {
// TODO-LLVM: JSPI suspension of the main thread is hooked into the shared wait code; remove once the shared sources have a platform hook for suspendable browser waits. See issue #414.
#if NATIVEAOT && TARGET_BROWSER && FEATURE_WASM_MANAGED_THREADS
            // NAOT-LLVM: The browser's main thread returns to the event loop while it waits (WasmJspi.Browser.Threads.cs).
            if (WasmJspi.CanSuspend)
            {
                WasmJspi.WaitForMonitor(_nativeMonitor, Timeout.Infinite);
                return;
            }
#endif
            Interop.Sys.LowLevelMonitor_Wait(_nativeMonitor);
        }

        private bool WaitCore(int timeoutMilliseconds)
        {
            Debug.Assert(timeoutMilliseconds >= -1);

            if (timeoutMilliseconds < 0)
            {
                WaitCore();
                return true;
            }

// TODO-LLVM: JSPI suspension of the main thread is hooked into the shared wait code; remove once the shared sources have a platform hook for suspendable browser waits. See issue #414.
#if NATIVEAOT && TARGET_BROWSER && FEATURE_WASM_MANAGED_THREADS
            // NAOT-LLVM: See WaitCore().
            if (WasmJspi.CanSuspend)
            {
                return WasmJspi.WaitForMonitor(_nativeMonitor, timeoutMilliseconds);
            }
#endif

            return Interop.Sys.LowLevelMonitor_TimedWait(_nativeMonitor, timeoutMilliseconds);
        }

        private void Signal_ReleaseCore()
        {
// TODO-LLVM: JSPI suspension of the main thread is hooked into the shared wait code; remove once the shared sources have a platform hook for suspendable browser waits. See issue #414.
#if NATIVEAOT && TARGET_BROWSER && FEATURE_WASM_MANAGED_THREADS
            // NAOT-LLVM: Wake the browser's main thread if it waits for this monitor (WasmJspi.Browser.Threads.cs).
            if (WasmJspi.IsSupported)
            {
                WasmJspi.OnMonitorSignaled(_nativeMonitor);
            }
#endif
            Interop.Sys.LowLevelMonitor_Signal_Release(_nativeMonitor);
        }
    }
}
