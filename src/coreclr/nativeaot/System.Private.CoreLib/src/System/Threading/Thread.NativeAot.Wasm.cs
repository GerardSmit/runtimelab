// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if TARGET_BROWSER && FEATURE_WASM_MANAGED_THREADS
using System.Runtime.InteropServices;
#endif

namespace System.Threading
{
    public sealed partial class Thread
    {
        // NAOT-LLVM: Mono implements this as an internal call which writes the warning to the JS console. NativeAOT
        // writes it to stderr, which the browser host also sends to the console.
        private static unsafe void WarnAboutBlockingWait(char* stack, int length)
        {
            Internal.Console.Error.Write(new string(stack, 0, length) + Environment.NewLineConst);
        }

// TODO-LLVM: mirrors fields of the Mono thread that the JS interop reads through UnsafeAccessor; remove once the interop gets the thread data from a runtime-neutral API. See issue #415.
#if TARGET_BROWSER && FEATURE_WASM_MANAGED_THREADS
        // NAOT-LLVM: the fields of the Mono thread which the JS interop (System.Runtime.InteropServices.JavaScript) uses
        // through UnsafeAccessor: JSProxyContext.GetNativeThreadId and JSHostImplementation.SetHasExternalEventLoop.
#pragma warning disable CS0414 // only read through UnsafeAccessor
        // The pthread of the thread, which the JS interop sends the calls for the thread to.
        private long thread_id;
#pragma warning restore CS0414

        // Whether the thread may keep running the JS event loop of its web worker after its start method returns, as
        // the thread of a JSWebWorker does.
        private bool external_eventloop;

        // Called on the thread itself, when it starts or when it first runs managed code.
        private void InitializeBrowserThread()
        {
            thread_id = pthread_self();
        }

        // Whether the thread still runs the event loop of its web worker after its start method returned: its JS interop
        // keeps the runtime of the worker alive ("runtimeKeepalivePush"), until it uninstalls itself.
        private bool KeepsEventLoopRunning => external_eventloop && emscripten_runtime_keepalive_check() != 0;

        [LibraryImport("*")]
        [SuppressGCTransition]
        private static partial nint pthread_self();

        [LibraryImport("*")]
        [SuppressGCTransition]
        private static partial int emscripten_runtime_keepalive_check();
#endif
    }
}
