// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.ExceptionServices;
using System.Threading;

namespace System.Runtime.InteropServices.JavaScript
{
    // NAOT-LLVM: on a threaded browser build (WasmEnableThreads), the JS interop of NativeAOT is the one of
    // FEATURE_WASM_MANAGED_THREADS: a thread runs JS in its own JS realm, the main thread or the web worker of a
    // JSWebWorker, and the calls of other threads go to the thread which owns the JS objects. The Mono runtime sends them
    // with natives of its own; these are their NativeAOT counterparts, on top of Emscripten's proxying.
    //
    // The calls go through a proxying queue of our own, which a thread only runs from its event loop. Emscripten also
    // runs the tasks of its system queue while the main thread waits for a lock or another thread, so a JS call there
    // could call back into managed code in the middle of a wait inside the runtime. As a consequence, a synchronous call
    // to the main thread (a JSImport from a thread without JS interop of its own, or SynchronizationContext.Send) waits
    // until the main thread returns to its event loop: with JSPI ("WasmEnableJspi"), a blocking wait of the main thread
    // does, without it the call blocks for good if the main thread waits for the calling thread.
    internal static unsafe partial class JSThreads
    {
        private static nint s_queue;

        private static nint Queue
        {
            get
            {
                nint queue = s_queue;
                if (queue == 0)
                {
                    nint newQueue = em_proxying_queue_create();
                    queue = Interlocked.CompareExchange(ref s_queue, newQueue, 0);
                    if (queue == 0)
                    {
                        queue = newQueue;
                    }
                    else
                    {
                        em_proxying_queue_destroy(newQueue);
                    }
                }
                return queue;
            }
        }

        // The arguments of a synchronous call, on the stack of the calling thread.
        private struct SyncCall
        {
            public nint Arg1;
            public nint Arg2;
            public nint Exception; // a GCHandle of the exception which the call threw
        }

        // The arguments of an asynchronous call, which the target thread frees.
        private struct AsyncCall
        {
            public nint Arg1;
            public nint Arg2;
        }

        public static void ReleaseCSOwnedObjectPost(nint targetNativeTID, nint jsHandle)
        {
            // The thread may have ended, and its JS objects with it.
            Post(targetNativeTID, &ReleaseCSOwnedObject, (void*)jsHandle);
        }

        public static void CancelPromisePost(nint targetNativeTID, nint taskHolderGCHandle)
        {
            Post(targetNativeTID, &CancelPromise, (void*)taskHolderGCHandle);
        }

        public static void ResolveOrRejectPromisePost(nint targetNativeTID, nint data)
        {
            // The JS of the target thread frees the arguments (ReceiverShouldFree).
            if (!Post(targetNativeTID, &ResolveOrRejectPromise, (void*)data))
            {
                NativeMemory.Free((void*)data);
            }
        }

        public static void InvokeJSImportAsyncPost(nint targetNativeTID, nint signature, nint args)
        {
            var call = (AsyncCall*)NativeMemory.Alloc((nuint)sizeof(AsyncCall));
            call->Arg1 = signature;
            call->Arg2 = args;
            if (!Post(targetNativeTID, &InvokeJSImportAsync, call))
            {
                NativeMemory.Free((void*)args);
                NativeMemory.Free(call);
                ThrowTargetThreadEnded();
            }
        }

        public static void InvokeJSImportSyncSend(nint targetNativeTID, nint signature, nint args)
        {
            Send(targetNativeTID, &InvokeJSImportSync, signature, args);
        }

        public static void InvokeJSFunctionSend(nint targetNativeTID, nint functionHandle, nint data)
        {
            Send(targetNativeTID, &InvokeJSFunction, functionHandle, data);
        }

        // JSSynchronizationContext: pumps the context of the target thread on the next turn of its event loop.
        public static void ScheduleSynchronizationContext(nint targetNativeTID)
        {
            if (targetNativeTID == JSProxyContext.GetNativeThreadId())
            {
                Interop.Runtime.ScheduleSynchronizationContext();
            }
            else
            {
                Post(targetNativeTID, &ScheduleSynchronizationContextCallback, null);
            }
        }

        private static bool Post(nint targetNativeTID, delegate* unmanaged<void*, void> callback, void* arg)
        {
            return emscripten_proxy_async(Queue, targetNativeTID, callback, arg);
        }

        private static void Send(nint targetNativeTID, delegate* unmanaged<void*, void> callback, nint arg1, nint arg2)
        {
            SyncCall call = new SyncCall { Arg1 = arg1, Arg2 = arg2 };
            if (!emscripten_proxy_sync(Queue, targetNativeTID, callback, &call))
            {
                ThrowTargetThreadEnded();
            }

            if (call.Exception != 0)
            {
                GCHandle handle = GCHandle.FromIntPtr(call.Exception);
                var exception = (Exception)handle.Target!;
                handle.Free();
                ExceptionDispatchInfo.Throw(exception);
            }
        }

        private static void ThrowTargetThreadEnded()
        {
            // Not a resource string: this is specific to this runtime.
            throw new InvalidOperationException("The thread which owns the JS objects has ended.");
        }

        private static void CaptureException(SyncCall* call, Exception e)
        {
            call->Exception = GCHandle.ToIntPtr(GCHandle.Alloc(e));
        }

        [UnmanagedCallersOnly]
        private static void ReleaseCSOwnedObject(void* arg)
        {
            Interop.Runtime.ReleaseCSOwnedObject((nint)arg);
        }

        [UnmanagedCallersOnly]
        private static void CancelPromise(void* arg)
        {
            Interop.Runtime.CancelPromise((nint)arg);
        }

        [UnmanagedCallersOnly]
        private static void ResolveOrRejectPromise(void* arg)
        {
            Interop.Runtime.ResolveOrRejectPromise((nint)arg);
        }

        [UnmanagedCallersOnly]
        private static void InvokeJSImportAsync(void* arg)
        {
            var call = (AsyncCall*)arg;
            nint signature = call->Arg1;
            nint args = call->Arg2;
            NativeMemory.Free(call);
            // The JS of this thread frees the arguments (ReceiverShouldFree), and completes the task on failure.
            Interop.Runtime.InvokeJSImportSync(signature, args);
        }

        [UnmanagedCallersOnly]
        private static void InvokeJSImportSync(void* arg)
        {
            var call = (SyncCall*)arg;
            try
            {
                Interop.Runtime.InvokeJSImportSync(call->Arg1, call->Arg2);
            }
            catch (Exception e)
            {
                CaptureException(call, e);
            }
        }

        [UnmanagedCallersOnly]
        private static void InvokeJSFunction(void* arg)
        {
            var call = (SyncCall*)arg;
            try
            {
                Interop.Runtime.InvokeJSFunction(call->Arg1, call->Arg2);
            }
            catch (Exception e)
            {
                CaptureException(call, e);
            }
        }

        [UnmanagedCallersOnly]
        private static void ScheduleSynchronizationContextCallback(void* _)
        {
            Interop.Runtime.ScheduleSynchronizationContext();
        }

        [LibraryImport("*")]
        private static partial nint em_proxying_queue_create();

        [LibraryImport("*")]
        private static partial void em_proxying_queue_destroy(nint queue);

        [LibraryImport("*")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static partial bool emscripten_proxy_async(nint queue, nint targetThread, delegate* unmanaged<void*, void> callback, void* arg);

        [LibraryImport("*")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static partial bool emscripten_proxy_sync(nint queue, nint targetThread, delegate* unmanaged<void*, void> callback, void* arg);
    }
}
