// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.ExceptionServices;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.InteropServices.JavaScript
{
    // On a threaded browser build (WasmEnableThreads), JS runs on the main thread, and the web workers
    // which run the other threads only host WASM. Like the other runtimes do for the threads which have no
    // JS interop of their own, NativeAOT runs the JS interop of every thread on the main thread:
    // - Emscripten proxies the calls of the interop into JS to the main thread, and waits for them to
    //   complete (see "DotNetJsThreads.lib.js" of the build integration). The main thread runs them from
    //   its event loop, or while it waits for a lock or another thread itself.
    // - The proxies of JS objects and promises are shared by all threads, and locked like on the other
    //   runtimes.
    // - The main thread has a synchronization context which posts to its event loop, so that the
    //   continuations of the "await"s of code which runs there, such as a [JSExport], run there too.
    // - The promises of the tasks returned to JS are resolved from the event loop of the main thread, after
    //   the call which returned them.
    internal static unsafe partial class JSMainThread
    {
        private static nint s_queue;
        private static readonly MainThreadSynchronizationContext s_synchronizationContext = new();

        public static TaskScheduler TaskScheduler { get; } = new MainThreadTaskScheduler();

        public static void InstallSynchronizationContext()
        {
            SynchronizationContext.SetSynchronizationContext(s_synchronizationContext);
        }

        // A queue of our own, which the main thread only runs from its event loop: Emscripten runs the tasks of
        // its system queue while the main thread waits for a lock or another thread too.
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

        private sealed class WorkItem(SendOrPostCallback callback, object? state, bool captureException)
        {
            public Exception? Exception;

            public void Run()
            {
                if (!captureException)
                {
                    callback(state);
                    return;
                }

                try
                {
                    callback(state);
                }
                catch (Exception e)
                {
                    Exception = e;
                }
            }
        }

        [UnmanagedCallersOnly]
        private static void Run(void* arg)
        {
            ((WorkItem)GCHandle.FromIntPtr((nint)arg).Target!).Run();
        }

        [UnmanagedCallersOnly]
        private static void RunAndFree(void* arg)
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)arg);
            var workItem = (WorkItem)handle.Target!;
            handle.Free();
            workItem.Run();
        }

        [LibraryImport("*")]
        [SuppressGCTransition]
        [return: MarshalAs(UnmanagedType.U1)]
        private static partial bool emscripten_is_main_runtime_thread();

        [LibraryImport("*")]
        [SuppressGCTransition]
        private static partial nint emscripten_main_runtime_thread_id();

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

        private sealed class MainThreadSynchronizationContext : SynchronizationContext
        {
            public override SynchronizationContext CreateCopy() => this;

            // Runs the callback on the main thread, once it returns to its event loop.
            public override void Post(SendOrPostCallback d, object? state)
            {
                GCHandle handle = GCHandle.Alloc(new WorkItem(d, state, captureException: false));
                if (!emscripten_proxy_async(Queue, emscripten_main_runtime_thread_id(), &RunAndFree, (void*)GCHandle.ToIntPtr(handle)))
                {
                    handle.Free();
                    throw new InvalidOperationException("The main thread does not accept work anymore.");
                }
            }

            // Like on the other runtimes, this blocks for good when the main thread waits for the calling one.
            public override void Send(SendOrPostCallback d, object? state)
            {
                if (emscripten_is_main_runtime_thread())
                {
                    d(state);
                    return;
                }

                var workItem = new WorkItem(d, state, captureException: true);
                GCHandle handle = GCHandle.Alloc(workItem);
                try
                {
                    if (!emscripten_proxy_sync(Queue, emscripten_main_runtime_thread_id(), &Run, (void*)GCHandle.ToIntPtr(handle)))
                    {
                        throw new InvalidOperationException("The main thread does not accept work anymore.");
                    }
                }
                finally
                {
                    handle.Free();
                }

                if (workItem.Exception is Exception e)
                {
                    ExceptionDispatchInfo.Throw(e);
                }
            }
        }

        private sealed class MainThreadTaskScheduler : TaskScheduler
        {
            protected override void QueueTask(Task task) => s_synchronizationContext.Post(static state =>
            {
                var (scheduler, queuedTask) = ((MainThreadTaskScheduler, Task))state!;
                scheduler.TryExecuteTask(queuedTask);
            }, (this, task));

            protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

            protected override IEnumerable<Task>? GetScheduledTasks() => null;
        }
    }
}
