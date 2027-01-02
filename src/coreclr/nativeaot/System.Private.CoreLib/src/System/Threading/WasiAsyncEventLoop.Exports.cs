// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace System.Threading
{
    // Methods that return a task as async exports, with the callback ABI of the component model: the export starts the
    // method, and when it does not complete at once, returns to the host with the waitable set to wait for. The host then
    // calls the callback for each event, until the callback tells that the export is done. No stack is left in between,
    // which suits tasks: their continuations are on the heap.
    //
    // All exports that run share the event loop: a callback runs whatever work there is, also of the others. But the host
    // only calls one of them for an event, and each has to return its own result. So one of them, the driver, waits for the
    // waitable set of the event loop. The others wait for a set of their own, with only a stream in it that wakes them:
    // when their task completed, or when the driver is done and another one has to take over.
    internal static unsafe partial class WasiAsyncEventLoop
    {
        // What an export or its callback returns.
        private const int CallbackExit = 0;
        private const int CallbackYield = 1;
        private const int CallbackWait = 2; // The waitable set is in the bits above the low 4.

        private static readonly Dictionary<int, ExportTask> s_exports = new();
        private static int s_lastExportId;
        private static ExportTask? s_currentExport;
        private static ExportTask? s_driver;

        // The export goes on after it returned its result when there is something to do afterwards, such as writing the
        // rest of a stream that is part of the result.
        internal static int StartExport<T>(Func<CancellationToken, Task<T>> start, Action<T> returnResult, Func<T, Task>? afterReturn) =>
            new ExportTask(task =>
            {
                T result = ((Task<T>)task).GetAwaiter().GetResult();
                returnResult(result);
                return afterReturn?.Invoke(result);
            }).Start(start);

        internal static int StartExport(Func<CancellationToken, Task> start, Action returnResult) =>
            new ExportTask(task =>
            {
                task.GetAwaiter().GetResult();
                returnResult();
                return null;
            }).Start(start);

        internal static int ContinueExport(int code, int waitable, int payload) =>
            s_exports[Interop.ContextGet()].Continue((WasiEvent)code, waitable, payload);

        // Called before a waitable leaves the waitable set of the event loop. The host may already be about to call the
        // driver for an event of that waitable, and fails when it is gone by then. The wake-up is an event that stays.
        private static void OnWaitableLeaving()
        {
            if (s_driver is not null && s_driver != s_currentExport)
            {
                s_driver.Wake();
            }
        }

        // The reads of exports that ended, and those that synchronous exports asked for.
        private static readonly Dictionary<int, Copy> s_stoppedReads = new();

        // TODO-LLVM: stops the reads that an export started before it ends, and starts them again in the next one; remove
        // once wasmtime 48, the long-term support version, is out of use: 51.0.0 is the first one without the need. See issue #681.
        //
        // Otherwise the host fails when a value arrives after the export: it makes the thread that started the read the
        // current one, to allocate memory. Nobody may be waiting for the value, so a read does not keep the export alive.
        // It stays stopped on purpose until another export runs: without one, no code of the component could get the value.
        // The code that awaits a read does not run here. Main is no such export, and has a single task until its end.
        private static void StopReads(ExportTask export)
        {
            List<Copy>? reads = null;
            foreach (Waitable waitable in s_waitables.Values)
            {
                if (waitable is Copy copy && copy.Reader == export)
                {
                    (reads ??= new List<Copy>()).Add(copy);
                }
            }
            reads?.ForEach(static read => read.Stop());
        }

        private static void RestartReads()
        {
            if (s_stoppedReads.Count != 0)
            {
                Copy[] reads = [.. s_stoppedReads.Values];
                s_stoppedReads.Clear();
                foreach (Copy read in reads)
                {
                    read.Restart();
                }
            }
        }

        // A blocking wait of one export cannot wait for the same set as the driver, since the host would call the driver
        // for the event, and that only runs once the wait is over. It takes the waitables with it for the time of the wait.
        // Returns the waitable set to give them back to, or 0 when there is nothing to do.
        private static int DetachWaitables()
        {
            if (s_driver is null || s_driver == s_currentExport)
            {
                return 0;
            }

            int driverSet = GetWaitableSet();
            s_driver.Wake();
            // Without a driver, a nested wait has nothing to detach, and the export does not become one before it returns.
            s_detachedDriver = s_driver;
            s_driver = null;
            MoveWaitables(Interop.WaitableSetNew());
            return driverSet;
        }

        private static ExportTask? s_detachedDriver;

        private static void AttachWaitables(int driverSet)
        {
            if (driverSet != 0)
            {
                int waitSet = s_waitableSet;
                MoveWaitables(driverSet);
                Interop.WaitableSetDrop(waitSet);
                s_driver = s_detachedDriver;
                s_detachedDriver = null;
            }
        }

        private static void MoveWaitables(int set)
        {
            s_waitableSet = set;
            foreach (int waitable in s_waitables.Keys)
            {
                Interop.WaitableJoin(waitable, set);
            }
        }

        // A call to an async export that has not returned yet.
        private sealed class ExportTask
        {
            private readonly int _id;
            private readonly Func<Task, Task?> _returnResult;
            private readonly CancellationTokenSource _cancellation = new();
            private Task? _task;
            private bool _returned;

            // The stream that wakes the export. It has no data; a read that waits for an element is what the host sees.
            private int _wakeReader;
            private int _wakeWriter;
            private bool _wakeReadPending;
            private bool _woken;
            private int _ownSet;

            // Whether the host has control and calls the callback for the next event.
            private bool _waiting;

            internal ExportTask(Func<Task, Task?> returnResult)
            {
                _returnResult = returnResult;
                _id = ++s_lastExportId;
            }

            internal int Start(Func<CancellationToken, Task> start)
            {
                s_exports.Add(_id, this);
                // The host keeps this value for each task, and it is the one of the current task in the callback.
                Interop.ContextSet(_id);
                return Run(start);
            }

            internal int Continue(WasiEvent code, int waitable, int payload)
            {
                _waiting = false;
                return Run(null, code, waitable, payload);
            }

            // Whether the event was the one that wakes the export. A blocking wait can get it too.
            internal bool OnWakeEvent(int waitable)
            {
                if (waitable != _wakeReader)
                {
                    return false;
                }

                _wakeReadPending = false;
                _woken = false;
                return true;
            }

            private int Run(Func<CancellationToken, Task>? start, WasiEvent code = WasiEvent.None, int waitable = 0, int payload = 0)
            {
                ExportTask? previousExport = s_currentExport;
                bool previousCanWait = s_canWait;
                s_currentExport = this;
                s_canWait = true;
                try
                {
                    RestartReads();
                    if (start is not null)
                    {
                        // An exception that the method throws at once comes out here, like one of the task in ReturnResult.
                        SetTask(start(_cancellation.Token));
                    }
                    else if (code == WasiEvent.TaskCancelled)
                    {
                        _cancellation.Cancel();
                    }
                    else
                    {
                        OnEvent(code, waitable, payload);
                    }

                    RunWork();
                    while (_task!.IsCompleted)
                    {
                        if (!Return())
                        {
                            Exit();
                            return CallbackExit;
                        }
                        RunWork();
                    }

                    if (HasWork)
                    {
                        // The host calls the callback again after it ran what else there is.
                        return CallbackYield;
                    }

                    return CallbackWait | (PrepareWait() << 4);
                }
                finally
                {
                    s_currentExport = previousExport;
                    s_canWait = previousCanWait;
                }
            }

            private void SetTask(Task task)
            {
                _task = task;
                if (!task.IsCompleted)
                {
                    task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(Wake);
                }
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

            private int PrepareWait()
            {
                if (_wakeReader == 0)
                {
                    long ends = Interop.StreamNew();
                    _wakeReader = (int)ends;
                    _wakeWriter = (int)(ends >> 32);
                }
                if (!_wakeReadPending)
                {
                    int status = Interop.StreamRead(_wakeReader, null, 1);
                    Debug.Assert(status == CopyBlocked);
                    _wakeReadPending = true;
                }

                int set;
                if (s_driver is null || s_driver == this)
                {
                    s_driver = this;
                    set = GetWaitableSet();
                }
                else
                {
                    if (_ownSet == 0)
                    {
                        _ownSet = Interop.WaitableSetNew();
                    }
                    set = _ownSet;
                }

                Interop.WaitableJoin(_wakeReader, set);
                _waiting = true;
                return set;
            }

            // Makes the host call the callback, if it is waiting for an event.
            internal void Wake()
            {
                if (_waiting && !_woken)
                {
                    _woken = true;
                    int status = Interop.StreamWrite(_wakeWriter, null, 1);
                    Debug.Assert((CopyState)(status & 0xF) == CopyState.Completed);
                }
            }

            private void Exit()
            {
                s_exports.Remove(_id);
                StopReads(this);
                if (s_driver == this)
                {
                    s_driver = null;
                }
                if (s_driver is null || HasWork || s_stoppedReads.Count != 0)
                {
                    // The host does not wait for the waitables of the event loop anymore, or there is work left to run or
                    // a read to start again, so another export has to. One that is not waiting is about to run, and does
                    // that itself. This also goes for an export that was woken to take over and is done itself: it has to
                    // pass that on.
                    foreach (ExportTask other in s_exports.Values)
                    {
                        if (other._waiting)
                        {
                            other.Wake();
                            break;
                        }
                    }
                }

                if (_wakeReader != 0)
                {
                    // An end can only be dropped when it does nothing, and only be cancelled outside of a set.
                    Interop.WaitableJoin(_wakeReader, 0);
                    if (_wakeReadPending)
                    {
                        Interop.StreamCancelRead(_wakeReader);
                    }
                    Interop.StreamDropReadable(_wakeReader);
                    Interop.StreamDropWritable(_wakeWriter);
                }
                if (_ownSet != 0)
                {
                    Interop.WaitableSetDrop(_ownSet);
                }
                _cancellation.Dispose();
            }
        }
    }
}
