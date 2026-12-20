// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Tasks;
#if !NATIVEAOT
using System.Runtime.InteropServices;
#endif

namespace System.Runtime.CompilerServices
{
    public static partial class AsyncHelpers
    {
// TODO-LLVM: async entry point handling without the CoreCLR browser host's main promise QCalls; remove once the shared browser host supports NativeAOT. See issue #415.
#if NATIVEAOT
        // NAOT-LLVM: the SystemJS_* "main promise" QCalls live in the CoreCLR browser host
        // (System.Native.Browser), which NativeAOT does not link against. The main thread
        // cannot block here either, so return to the event loop and let the entry point's
        // task complete from there: a failure terminates the program like any other unhandled
        // exception, and a completed 'Task<int>' entry point exits with its result.

        /// <summary>
        /// This method is intended to be used by a compiler-generated async entry point.
        /// </summary>
        /// <param name="task">The result from the main entry point to await.</param>
        public static void HandleAsyncEntryPoint(Task task)
        {
            if (task.IsCompleted)
            {
                task.GetAwaiter().GetResult();
                return;
            }

            task.ContinueWith(static t =>
            {
                if (!t.IsCompletedSuccessfully)
                {
                    FailAsyncEntryPoint(t);
                }
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// This method is intended to be used by a compiler-generated async entry point.
        /// </summary>
        /// <param name="task">The result from the main entry point to await.</param>
        public static int HandleAsyncEntryPoint(Task<int> task)
        {
            if (task.IsCompleted)
            {
                return task.GetAwaiter().GetResult();
            }

            task.ContinueWith(static t =>
            {
                if (!t.IsCompletedSuccessfully)
                {
                    FailAsyncEntryPoint(t);
                }

                Environment.Exit(t.Result);
            }, TaskScheduler.Default);

            // The real exit code is passed to Environment.Exit once the task completes.
            return 0;
        }

        private static void FailAsyncEntryPoint(Task task)
        {
            Exception exception = task.IsCanceled
                ? new TaskCanceledException(task)
                : task.Exception!.InnerException ?? task.Exception;
            Environment.FailFast(exception.Message, exception);
        }
#else
        public static void HandleAsyncEntryPoint(Task task)
        {
            SystemJS_MarkAsyncMain();
            task.ContinueWith(t =>
            {
                if (t.IsCanceled)
                {
                    CancelMainPromise();
                }
                else if (t.IsFaulted)
                {
                    RejectMainPromise(t.Exception);
                }
                else
                {
                    SystemJS_ResolveMainPromise(0);
                }
            }, TaskScheduler.Default);
        }

        public static int HandleAsyncEntryPoint(Task<int> task)
        {
            SystemJS_MarkAsyncMain();
            task.ContinueWith(t =>
            {
                if (t.IsCanceled)
                {
                    CancelMainPromise();
                }
                else if (t.IsFaulted)
                {
                    RejectMainPromise(t.Exception);
                }
                else
                {
                    SystemJS_ResolveMainPromise(t.Result);
                }
            }, TaskScheduler.Default);
            // dummy exit code, real exit code will be passed via SystemJS_ResolveMainPromise
            return 0x0BADF00D;
        }

        private static void CancelMainPromise()
        {
            string message = "Task was canceled";
            SystemJS_RejectMainPromise(message, message.Length, string.Empty, 0);
        }

        private static void RejectMainPromise(Exception ex)
        {
            Exception inner = ex.InnerException ?? ex;
            string message = inner.GetType().Name + ": " + (inner.Message ?? "");
            string stackTrace = inner.StackTrace ?? "";
            SystemJS_RejectMainPromise(message, message.Length, stackTrace, stackTrace.Length);
        }

        [LibraryImport(RuntimeHelpers.QCall)]
        private static partial void SystemJS_MarkAsyncMain();

        [LibraryImport(RuntimeHelpers.QCall)]
        private static unsafe partial void SystemJS_RejectMainPromise(
            [MarshalAs(UnmanagedType.LPWStr)] string pMessage, int messageLength,
            [MarshalAs(UnmanagedType.LPWStr)] string pStackTrace, int stackTraceLength);

        [LibraryImport(RuntimeHelpers.QCall)]
        private static partial void SystemJS_ResolveMainPromise(int exitCode);
#endif // NATIVEAOT
    }
}
