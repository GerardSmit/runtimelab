// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace System.Threading
{
    // Methods that return a task as async exports, for applications with threads. As without threads (see
    // WasiAsyncEventLoop.Exports.cs) they have the callback ABI, but the methods run on the thread pool and the event loop has
    // a thread of its own. So an export only waits for a stream that wakes it when its task completed.
    //
    // The host runs the code of one export or callback at a time, also while that code waits, and the C library gives them
    // all the same thread-local storage, which makes them one thread for .NET. So they must not run code of the application:
    // while that blocks, no other export could start or end. The result has to come from the export itself, though.
    internal static unsafe partial class WasiAsyncEventLoop
    {
        // What an export or its callback returns.
        private const int CallbackExit = 0;
        private const int CallbackWait = 2; // The waitable set is in the bits above the low 4.

        private static readonly Dictionary<int, ExportTask> s_exports = new();
        private static int s_lastExportId;

        // The export goes on after it returned its result when there is something to do afterwards, such as writing the
        // rest of a stream that is part of the result.
        internal static int StartExport<T>(Func<CancellationToken, Task<T>> start, Action<T> returnResult, Func<T, Task>? afterReturn) =>
            new ExportTask(task =>
            {
                T result = ((Task<T>)task).GetAwaiter().GetResult();
                returnResult(result);
                // Task.Run makes a cancelled task of null.
                return afterReturn is null ? null : Task.Run(() => afterReturn(result) ?? Task.CompletedTask);
            }).Start(cancellationToken => Task.Run(() => start(cancellationToken), CancellationToken.None));

        internal static int StartExport(Func<CancellationToken, Task> start, Action returnResult) =>
            new ExportTask(task =>
            {
                task.GetAwaiter().GetResult();
                returnResult();
                return null;
            }).Start(cancellationToken => Task.Run(() => start(cancellationToken), CancellationToken.None));

#pragma warning disable IDE0060 // The stream is the only waitable, and has no data.
        internal static int ContinueExport(int code, int waitable, int payload) =>
            s_exports[GetTaskContext()].Continue((WasiEvent)code);
#pragma warning restore IDE0060

        // The C library keeps a value for each task. The one that the host keeps is its stack pointer.
        [LibraryImport("*", EntryPoint = "__wasilibc_task_context_get")]
        private static partial int GetTaskContext();

        [LibraryImport("*", EntryPoint = "__wasilibc_task_context_set")]
        private static partial void SetTaskContext(int value);

        // A call to an async export that has not returned yet.
        private sealed class ExportTask
        {
            private readonly int _id;
            private readonly Func<Task, Task?> _returnResult;
            private readonly CancellationTokenSource _cancellation = new();
            private Task? _task;
            private bool _returned;

            // The set that the host waits for, with the stream that wakes the export. It has no data; a read that waits for
            // an element is what the host sees.
            private readonly int _set;
            private readonly int _wakeReader;
            private readonly int _wakeWriter;
            private bool _wakeReadPending;
            private bool _woken;

            internal ExportTask(Func<Task, Task?> returnResult)
            {
                _returnResult = returnResult;
                _id = ++s_lastExportId;
                long ends = Interop.StreamNew();
                _wakeReader = (int)ends;
                _wakeWriter = (int)(ends >> 32);
                _set = Interop.WaitableSetNew();
                Interop.WaitableJoin(_wakeReader, _set);
            }

            internal int Start(Func<CancellationToken, Task> start)
            {
                s_exports.Add(_id, this);
                SetTaskContext(_id);
                s_canMainThreadWait = true;
                SetTask(start(_cancellation.Token));
                return Wait();
            }

            internal int Continue(WasiEvent code)
            {
                s_canMainThreadWait = true;
                if (code == WasiEvent.TaskCancelled)
                {
                    Task.Run(_cancellation.Cancel);
                }
                else
                {
                    _wakeReadPending = false;
                    _woken = false;
                }

                while (_task!.IsCompleted)
                {
                    if (!Return())
                    {
                        Exit();
                        s_canMainThreadWait = false;
                        return CallbackExit;
                    }
                }
                return Wait();
            }

            private void SetTask(Task task)
            {
                _task = task;
                task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(Wake);
            }

            // No other thread runs between the look at the task and the return to the host.
            private int Wait()
            {
                if (!_wakeReadPending)
                {
                    int status = Interop.StreamRead(_wakeReader, null, 1);
                    Debug.Assert(status == CopyBlocked);
                    _wakeReadPending = true;
                }
                s_canMainThreadWait = false;
                return CallbackWait | (_set << 4);
            }

            private void Wake()
            {
                if (_woken || !_wakeReadPending)
                {
                    // The export is running, or has ended.
                    return;
                }

                _woken = true;
                int status = Interop.StreamWrite(_wakeWriter, null, 1);
                Debug.Assert((CopyState)(status & 0xF) == CopyState.Completed);
            }

            // Hands the result to the caller once. Returns whether the export goes on after that.
            private bool Return()
            {
                if (_returned)
                {
                    _task!.GetAwaiter().GetResult();
                    return false;
                }

                _returned = true;
                if (_task!.IsCanceled && _cancellation.IsCancellationRequested)
                {
                    // The host cancelled the call, and the method agreed.
                    Interop.TaskCancel();
                    return false;
                }

                // An exception that the method did not handle leaves the export, which ends the component.
                Task? next = _returnResult(_task);
                if (next is null)
                {
                    return false;
                }
                SetTask(next);
                return true;
            }

            private void Exit()
            {
                s_exports.Remove(_id);
                // An end can only be dropped when it does nothing, and only be cancelled outside of a set.
                Interop.WaitableJoin(_wakeReader, 0);
                if (_wakeReadPending)
                {
                    Interop.StreamCancelRead(_wakeReader);
                    _wakeReadPending = false;
                }
                Interop.StreamDropReadable(_wakeReader);
                Interop.StreamDropWritable(_wakeWriter);
                Interop.WaitableSetDrop(_set);
            }
        }
    }
}
