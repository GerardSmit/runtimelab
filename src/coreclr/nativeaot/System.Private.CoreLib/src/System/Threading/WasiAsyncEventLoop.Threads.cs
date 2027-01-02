// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace System.Threading
{
    // The part of the event loop for applications with the cooperative threads of the component model. One thread waits for
    // the events of all waitables and completes their tasks, whose continuations run on the thread pool. Other code that
    // waits blocks its thread, and timers have a thread of their own, as on other platforms.
    //
    // All threads use the state of the event loop without a lock: one thread runs at a time, and another one only gets a
    // turn when the code waits or yields, which includes calls that cancel something. Code that starts an operation relies on
    // that too: nothing completes before it has the task.
    internal static unsafe partial class WasiAsyncEventLoop
    {
        // The thread only completes tasks.
        private const int EventLoopStackSize = 256 * 1024;

        private static Thread? s_thread;

        private static void EnsureEventLoopThread()
        {
            if (s_thread is null)
            {
                var thread = new Thread(RunEventLoop, EventLoopStackSize) { IsBackground = true, Name = ".NET Event Loop" };
                thread.UnsafeStart();
                s_thread = thread;
            }
        }

        private static void RunEventLoop()
        {
            int* payload = stackalloc int[2];
            while (true)
            {
                // The set can be empty. The application hangs if nothing else can end its waits either, which the host reports.
                int code = Interop.WaitableSetWait(GetWaitableSet(), payload);
                if (s_waitables.TryGetValue(payload[0], out Waitable? waitable))
                {
                    waitable.OnEvent((WasiEvent)code, payload[1]);
                }
            }
        }

        private static bool s_canMainThreadWait;

        // Called before managed Main starts.
        internal static void OnMainStarting() => s_canMainThreadWait = true;

        // The host traps when a synchronous export waits or yields. All exports run on the main thread for .NET, which only
        // can wait in Main and in an async export.
        internal static void ThrowIfWaitIsNotSupported()
        {
            if (!s_canMainThreadWait && Environment.CurrentManagedThreadId == ManagedThreadId.IdMainThread)
            {
                throw new PlatformNotSupportedException();
            }
        }

        // The code that awaits an operation can run as part of its completion, and not on the thread of the event loop.
        private static void CompleteLater(ref bool completed, Action complete)
        {
            completed = true; // Too late to cancel it.
            ThreadPool.UnsafeQueueUserWorkItem(static complete => complete(), complete, preferLocal: false);
        }

        // What runs before the application exits: System.Net.Sockets lets the rest of its data go out.
        private static Action? s_beforeExit;

        internal static void SetBeforeExit(Action action) => s_beforeExit = action;

        internal static void OnExiting() => s_beforeExit?.Invoke();
    }
}
