// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace System.Threading
{
    // The event loop of single-threaded WASI preview 3 applications (WasiVersion=p3), on the async support of the
    // component model. Preview 3 has no "wasi:io/poll": an operation that does not complete at once is a waitable (such
    // as the subtask of a call to an async import), waitables are joined to a waitable set, and the set delivers one
    // event per completion. Preview 2 applications use the event loop of WasiEventLoop.cs.
    //
    // See https://github.com/WebAssembly/component-model/blob/main/design/mvp/Concurrency.md.
    internal static unsafe partial class WasiAsyncEventLoop
    {
        // The build integration always passes the value, so the compiler removes the event loop of the other version,
        // with its imports.
        [FeatureSwitchDefinition("System.Threading.WasiAsyncEventLoop.IsSupported")]
        internal static bool IsSupported => AppContext.TryGetSwitch("System.Threading.WasiAsyncEventLoop.IsSupported", out bool isSupported) && isSupported;

        // The set of all the waitables that the application waits for, created on first use.
        private static int s_waitableSet;
        private static readonly Dictionary<int, Waitable> s_waitables = new();
        private static Subtask? s_timer;
        private static long s_timerStart;
        private static ulong s_timerDuration;

        // Turns the result of a call to an async import (its "[async-lower]" function) into a task. The memory of the
        // parameters and of the results has to stay valid until the task completes.
        internal static Task AwaitSubtask(int status, CancellationToken cancellationToken) => AwaitSubtask(status, cancellationToken, null);

        // Calls notStarted when the call was cancelled before it took its parameters: the caller still has the handles in them.
        internal static Task AwaitSubtask(int status, CancellationToken cancellationToken, Action? notStarted)
        {
            SubtaskState state = (SubtaskState)(status & 0xF);
            int handle = status >>> 4;
            if (state == SubtaskState.Returned)
            {
                // The call completed at once, and has no subtask.
                Debug.Assert(handle == 0);
                return Task.CompletedTask;
            }

            var subtask = new Subtask(handle, notStarted);
            subtask.Register(cancellationToken);
            return subtask.Task;
        }

        // What a read or write of a stream or future returns when it did not complete at once.
        private const int CopyBlocked = -1;

        // Turns the result of a read or write of a stream or future (its "[async-lower]" function) into a task, which
        // returns the state in the low 4 bits (CopyState) and the number of elements above them. The buffer has to stay
        // valid and in place until the task completes. A cancelled operation completes the task too, with what was copied:
        // the token calls the function for cancelling it, which is one of the import, as they all are for streams.
        internal static Task<int> AwaitCopy(int status, int handle, Func<int, int> cancel, CancellationToken cancellationToken)
        {
            if (status != CopyBlocked)
            {
                return Task.FromResult(status);
            }

            var copy = new Copy(handle, cancel);
            copy.Register(cancellationToken);
            return copy.Task;
        }

        // Starts a read of a stream or future and returns its task, like AwaitCopy. The read can start again when the export
        // that started it ends first, see StopReads. Streams of numbers do not need that.
        internal static Task<int> AwaitRead(int handle, Func<int> read, Func<int, int> cancel, CancellationToken cancellationToken)
        {
            // A synchronous export ends before the read does, and is not allowed to cancel it.
            int status = CopyBlocked;
            if (s_canWait && (status = read()) != CopyBlocked)
            {
                return Task.FromResult(status);
            }

            var copy = new Copy(handle, cancel, read, isStarted: s_canWait);
            copy.Register(cancellationToken);
            return copy.Task;
        }

        // Cancels the read or write that the end of a stream or future waits for, if there is one.
        internal static void CancelCopy(int handle)
        {
            if (s_waitables.TryGetValue(handle, out Waitable? waitable))
            {
                ((Copy)waitable).Cancel();
            }
            else if (s_stoppedReads.TryGetValue(handle, out Copy? copy))
            {
                copy.Cancel();
            }
        }

        internal enum CopyState
        {
            Completed = 0,
            Dropped = 1,
            Cancelled = 2,
        }

        // A task that completes after the given time. There is one timer: a new one replaces the one before it, whose
        // task then never completes. This is what TimerQueue needs, which only waits for its next due time.
        internal static Task WaitForTimer(ulong nanoseconds)
        {
            Subtask? previous = s_timer;
            s_timer = null;
            previous?.Abandon();

            int status = Interop.WaitFor((long)nanoseconds);
            if ((SubtaskState)(status & 0xF) == SubtaskState.Returned)
            {
                return Task.CompletedTask;
            }

            s_timer = new Subtask(status >>> 4);
            s_timerStart = Stopwatch.GetTimestamp();
            s_timerDuration = nanoseconds;
            return s_timer.Task;
        }

        // A socket with an option that wasi:sockets 0.3 lacks is one of the preview 2 C library, and an application can bring
        // bindings for preview 2. The host only waits for their pollables in a call that blocks everything else. The event loop
        // makes that call when nothing else can happen but the timer, as on preview 2. Otherwise it looks at the pollables
        // from time to time: in each turn as long as that finds work, and less often after that. A check is a step of the
        // loop and not a work item: each one schedules the next, so the queue would never get empty, and events would wait
        // for the time slice of the thread pool.
        // TODO-LLVM: polls preview 2 pollables on a timer; remove once Socket needs no preview 2 socket. See issue #774.
        private const int ChecksWithoutDelay = 50;
        private const int ChecksWithShortDelay = 100;
        private const int ShortCheckDelayMs = 1;
        private const int LongCheckDelayMs = 10;
        private static bool s_checkPollables;
        private static bool s_checkingPollables;
        private static bool s_pollableWasReady;
        private static int s_idleChecks;

        // Whether the event loop has something to do before it waits for an event.
        private static bool HasWork => ThreadPool.PendingWorkItemCount != 0 || s_checkPollables;

        private static void RunWork()
        {
            ThreadPoolWorkQueue.Dispatch();
            CheckPollables();
        }

        // Returns whether it was time for a check.
        private static bool CheckPollables()
        {
            if (!s_checkPollables)
            {
                return false;
            }

            s_checkPollables = false;
            s_checkingPollables = true;
            s_pollableWasReady = false;
            WasiEventLoop.CheckPollables(null);
            s_checkingPollables = false;
            return true;
        }

        // Called when there are pollables: after each check, and when the first one is added.
        internal static void ScheduleCheckPollables()
        {
            s_idleChecks = !s_checkingPollables || s_pollableWasReady || OnlyTimerCanHappen ? 0 : s_idleChecks + 1;
            if (s_idleChecks < ChecksWithoutDelay)
            {
                s_checkPollables = true;
                return;
            }

            int milliseconds = s_idleChecks < ChecksWithShortDelay ? ShortCheckDelayMs : LongCheckDelayMs;
            AwaitSubtask(Interop.WaitFor((long)milliseconds * 1000 * 1000), CancellationToken.None)
                .ContinueWith(static _ => s_checkPollables = true, TaskScheduler.Default);
        }

        // Whether the timer is all that the event loop waits for besides pollables. The host cannot call an export during a
        // call that blocks, so a component whose async exports it uses does not block, even while none is running.
        private static bool OnlyTimerCanHappen =>
            s_lastExportId == 0 && s_waitables.Count == (s_timer is null || s_timer.Task.IsCompleted ? 0 : 1);

        internal static void OnPollableReady() => s_pollableWasReady = true;

        // How long a check may wait for a pollable, in nanoseconds.
        internal static ulong GetPollTimeout()
        {
            // Collecting the pollables of the sockets can complete an operation, and with that the wait.
            if (ThreadPool.PendingWorkItemCount != 0 || !OnlyTimerCanHappen || s_waitCondition!(s_waitState!))
            {
                return 0;
            }

            if (s_waitables.Count == 0)
            {
                return LongestPollNs;
            }

            ulong elapsed = (ulong)Stopwatch.GetElapsedTime(s_timerStart).Ticks * TimeSpan.NanosecondsPerTick;
            return elapsed < s_timerDuration ? Math.Min(s_timerDuration - elapsed, LongestPollNs) : 0;
        }

        // The rest of the check allocates before it polls. A garbage collection there can run a finalizer that queues a work
        // item, such as the one that drops a forgotten stream, and that waits until the poll ends. During the poll itself no
        // finalizer runs. The first call of an async export can have to wait for it too.
        private const ulong LongestPollNs = 1000UL * 1000 * 1000;

        // What the innermost RunUntil waits for.
        private static object? s_waitState;
        private static Func<object, bool>? s_waitCondition;

        // Runs the event loop until the task completes, and returns or throws its result.
        internal static T RunUntilCompleted<T>(Task<T> task)
        {
            RunUntilCompletedCore(task);
            return task.GetAwaiter().GetResult();
        }

        internal static void RunUntilCompleted(Task task)
        {
            RunUntilCompletedCore(task);
            task.GetAwaiter().GetResult();
        }

        private static void RunUntilCompletedCore(Task task) => Wait(task, Timeout.Infinite, CancellationToken.None);

        // Whether a blocking wait can run the event loop until it ends. The component model only lets the code of an async
        // export wait for a waitable set, which includes the "run" export that calls Main. It traps in a synchronous one.
        // Callers test IsSupported first: the compiler only removes code behind the switch itself.
        internal static bool CanWait => s_canWait;

        private static bool s_canWait;

        // Called before managed Main starts and after it ends.
        internal static void OnMainStarting() => s_canWait = true;
        internal static void OnMainEnded() => s_canWait = false;

        // What runs before the application exits, while it can still wait: System.Net.Sockets lets the rest of its data go
        // out. It is one method, which needs none of the events of the application domain.
        private static Action? s_beforeExit;

        internal static void SetBeforeExit(Action action) => s_beforeExit = action;

        internal static void OnExiting()
        {
            if (s_canWait)
            {
                s_beforeExit?.Invoke();
            }
        }

        internal static bool Wait(Task task, int millisecondsTimeout, CancellationToken cancellationToken)
        {
            if (WasiBlockingWait.IsSupported && WasiBlockingWait.OnWait(task, millisecondsTimeout) is Action onTurn)
            {
                return RunUntil(task, state =>
                {
                    if (((Task)state).IsCompleted)
                    {
                        return true;
                    }
                    onTurn();
                    return false;
                }, millisecondsTimeout, cancellationToken);
            }

            return RunUntil(task, static state => ((Task)state).IsCompleted, millisecondsTimeout, cancellationToken);
        }

        internal static bool Wait(ManualResetEventSlim resetEvent, int millisecondsTimeout, CancellationToken cancellationToken) =>
            RunUntil(resetEvent, static state => ((ManualResetEventSlim)state).IsSet, millisecondsTimeout, cancellationToken);

        // Runs the event loop on top of the waiting code until the condition holds; returns false when the timeout elapses
        // first. Waits can nest: a work item that the wait runs can wait itself. The outer wait then ends after the inner one.
        // As with other waits that run a message loop, a work item can enter a lock that the waiting code holds.
        private static bool RunUntil(object state, Func<object, bool> condition, int millisecondsTimeout, CancellationToken cancellationToken)
        {
            if (condition(state))
            {
                return true;
            }

            // Only ends the wait for an event: the loop below looks at the clock itself.
            long deadline = 0;
            Subtask? timeout = null;
            if (millisecondsTimeout != Timeout.Infinite)
            {
                deadline = Environment.TickCount64 + millisecondsTimeout;
                int status = Interop.WaitFor((long)millisecondsTimeout * 1000 * 1000);
                if ((SubtaskState)(status & 0xF) != SubtaskState.Returned)
                {
                    timeout = new Subtask(status >>> 4);
                }
            }

            // Work items run with the default contexts, and Dispatch resets them. The waiting code gets its own back.
            Thread thread = Thread.CurrentThread;
            ExecutionContext? executionContext = thread._executionContext;
            SynchronizationContext? synchronizationContext = thread._synchronizationContext;
            if (executionContext is not null)
            {
                ExecutionContext.RestoreChangedContextToThread(thread, null, executionContext);
            }
            thread._synchronizationContext = null;

            if (s_checkingPollables)
            {
                // A check of the pollables runs this code, and only schedules the next one when it is done.
                s_checkPollables = true;
            }

            object? outerState = s_waitState;
            Func<object, bool>? outerCondition = s_waitCondition;
            s_waitState = state;
            s_waitCondition = condition;

            int driverSet = DetachWaitables();
            try
            {
                while (true)
                {
                    ThreadPoolWorkQueue.Dispatch();
                    if (condition(state))
                    {
                        return true;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (millisecondsTimeout != Timeout.Infinite && Environment.TickCount64 >= deadline)
                    {
                        return false;
                    }

                    // After the condition, since this can wait for a pollable. That can complete the wait without a work item.
                    bool checkedPollables = CheckPollables();

                    // Only block when nothing is left to run. The work items that are left are not to starve the events
                    // either: Dispatch returns after a while even when there are more. An event can complete the wait
                    // without a work item, which the next turn sees before it blocks.
                    DeliverEvent(block: !checkedPollables && !HasWork && (timeout is null || !timeout.Task.IsCompleted));
                }
            }
            finally
            {
                timeout?.Abandon();
                AttachWaitables(driverSet);
                s_waitState = outerState;
                s_waitCondition = outerCondition;
                thread._synchronizationContext = synchronizationContext;
                ExecutionContext? currentContext = thread._executionContext;
                if (currentContext != executionContext)
                {
                    ExecutionContext.RestoreChangedContextToThread(thread, executionContext, currentContext);
                }
            }
        }

        // Waits for the next event of a waitable, or only looks whether there is one, and hands it to its waitable.
        private static void DeliverEvent(bool block)
        {
            // Waiting on an empty set is a deadlock, which the host reports.
            int* payload = stackalloc int[2];
            WasiEvent code;
            if (block)
            {
                code = (WasiEvent)Interop.WaitableSetWait(GetWaitableSet(), payload);
            }
            else
            {
                // Polling only returns the events that the host has delivered, and it delivers them when the code waits or yields.
                Interop.ThreadYield();
                code = (WasiEvent)Interop.WaitableSetPoll(GetWaitableSet(), payload);
            }
            OnEvent(code, payload[0], payload[1]);
        }

        private static void OnEvent(WasiEvent code, int handle, int payload)
        {
            if (code != WasiEvent.None && (s_currentExport is null || !s_currentExport.OnWakeEvent(handle)) &&
                s_waitables.TryGetValue(handle, out Waitable? waitable))
            {
                waitable.OnEvent(code, payload);
            }
        }

        private static int GetWaitableSet()
        {
            if (s_waitableSet == 0)
            {
                s_waitableSet = Interop.WaitableSetNew();
            }
            return s_waitableSet;
        }

        private enum WasiEvent
        {
            None = 0,
            Subtask = 1,
            StreamRead = 2,
            StreamWrite = 3,
            FutureRead = 4,
            FutureWrite = 5,
            TaskCancelled = 6,
        }

        private enum SubtaskState
        {
            Starting = 0,
            Started = 1,
            Returned = 2,
            CancelledBeforeStarted = 3,
            CancelledBeforeReturned = 4,
        }

        // A handle of the component instance that the event loop can wait for.
        private abstract class Waitable
        {
            protected Waitable(int handle)
            {
                Handle = handle;
            }

            protected int Handle { get; }

            internal abstract void OnEvent(WasiEvent code, int payload);

            protected void Join()
            {
                s_waitables.Add(Handle, this);
                Interop.WaitableJoin(Handle, GetWaitableSet());
            }

            // A waitable has to leave the set before it is cancelled or dropped.
            protected void Leave()
            {
                OnWaitableLeaving();
                Interop.WaitableJoin(Handle, 0);
                s_waitables.Remove(Handle);
            }
        }

        // The callee side of a call to an async import that has not returned yet.
        private sealed class Subtask : Waitable
        {
            private readonly TaskCompletionSource _completion = new();
            private readonly Action? _notStarted;
            private CancellationToken _cancellationToken;
            private CancellationTokenRegistration _cancellationRegistration;
            private bool _completed;
            private bool _abandoned;

            internal Subtask(int handle, Action? notStarted = null)
                : base(handle)
            {
                _notStarted = notStarted;
                Join();
            }

            internal Task Task => _completion.Task;

            internal void Register(CancellationToken cancellationToken)
            {
                _cancellationToken = cancellationToken;
                CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(static state => ((Subtask)state!).Cancel(), this);
                if (!_completed)
                {
                    _cancellationRegistration = registration;
                }
            }

            internal override void OnEvent(WasiEvent code, int payload)
            {
                Debug.Assert(code == WasiEvent.Subtask);
                OnState((SubtaskState)payload);
            }

            // Stops waiting without completing the task.
            internal void Abandon()
            {
                _abandoned = true;
                Cancel();
            }

            private void Cancel()
            {
                if (_completed)
                {
                    return;
                }

                // This waits until the callee confirms the cancellation, or returns in spite of it. The variant that does
                // not wait is not part of WASI 0.3 (wasmtime has it behind "component-model-more-async-builtins").
                Leave();
                Complete((SubtaskState)Interop.SubtaskCancel(Handle));
            }

            private void OnState(SubtaskState state)
            {
                // The first event of a subtask that could not start at once only tells that it did.
                if (state is SubtaskState.Starting or SubtaskState.Started)
                {
                    return;
                }

                Leave();
                Complete(state);
            }

            private void Complete(SubtaskState state)
            {
                _completed = true;
                Interop.SubtaskDrop(Handle);
                _cancellationRegistration.Dispose();
                if (_abandoned)
                {
                    return;
                }
                if (state == SubtaskState.CancelledBeforeStarted)
                {
                    _notStarted?.Invoke();
                }

                if (state == SubtaskState.Returned)
                {
                    _completion.TrySetResult();
                }
                else
                {
                    _completion.TrySetCanceled(_cancellationToken);
                }
            }
        }

        // A read or write of an end of a stream or future.
        private sealed class Copy : Waitable
        {
            private readonly TaskCompletionSource<int> _completion = new();
            private readonly Func<int, int> _cancel;
            // Starts a read again; null for one that does not depend on its export.
            private readonly Func<int>? _read;
            private CancellationTokenRegistration _cancellationRegistration;
            private bool _completed;
            private bool _stopped;
            // The result of a stopped read: "cancelled" without elements, unless it completed just before.
            private int _stoppedResult;

            internal Copy(int handle, Func<int, int> cancel, Func<int>? read = null, bool isStarted = true)
                : base(handle)
            {
                _cancel = cancel;
                _read = read;
                if (isStarted)
                {
                    Reader = read is null ? null : s_currentExport;
                    Join();
                }
                else
                {
                    AddStopped((int)CopyState.Cancelled);
                    s_driver?.Wake();
                }
            }

            // The export that a read belongs to, if it is not to outlive it.
            internal ExportTask? Reader { get; private set; }

            internal void Stop()
            {
                Leave();
                Reader = null;
                AddStopped(_cancel(Handle));
            }

            private void AddStopped(int result)
            {
                _stopped = true;
                _stoppedResult = result;
                s_stoppedReads.Add(Handle, this);
            }

            internal void Restart()
            {
                if (_completed)
                {
                    return;
                }

                _stopped = false;
                int status = _stoppedResult == (int)CopyState.Cancelled ? _read!() : _stoppedResult;
                if (status != CopyBlocked)
                {
                    Complete(status);
                    return;
                }
                Reader = s_currentExport;
                Join();
            }

            internal Task<int> Task => _completion.Task;

            internal void Register(CancellationToken cancellationToken)
            {
                CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(static state => ((Copy)state!).Cancel(), this);
                if (!_completed)
                {
                    _cancellationRegistration = registration;
                }
            }

            internal override void OnEvent(WasiEvent code, int payload)
            {
                Debug.Assert(code is WasiEvent.StreamRead or WasiEvent.StreamWrite or WasiEvent.FutureRead or WasiEvent.FutureWrite);
                Leave();
                Complete(payload);
            }

            internal void Cancel()
            {
                if (_completed)
                {
                    return;
                }
                if (_stopped)
                {
                    s_stoppedReads.Remove(Handle);
                    Complete(_stoppedResult);
                    return;
                }

                Leave();
                Complete(_cancel(Handle));
            }

            private void Complete(int payload)
            {
                _completed = true;
                _cancellationRegistration.Dispose();
                _completion.TrySetResult(payload);
            }
        }

#pragma warning disable SYSLIB1054 // LibraryImport does not pass WasmImportLinkage on to the import that it generates.
        private static class Interop
        {
            // The built-in functions of the component model.
            private const string Root = "$root";

            // The module of an interface in a component import, see WasiPreview3.wit in the build integration.
            private const string MonotonicClock = "wasi:clocks/monotonic-clock@0.3.0";

            [DllImport(Root, EntryPoint = "[waitable-set-new]"), WasmImportLinkage]
            internal static extern int WaitableSetNew();

            // The set has to be empty.
            [DllImport(Root, EntryPoint = "[waitable-set-drop]"), WasmImportLinkage]
            internal static extern void WaitableSetDrop(int set);

            [DllImport(Root, EntryPoint = "[waitable-set-wait]"), WasmImportLinkage]
            internal static extern int WaitableSetWait(int set, int* payload);

            [DllImport(Root, EntryPoint = "[waitable-set-poll]"), WasmImportLinkage]
            internal static extern int WaitableSetPoll(int set, int* payload);

            // Lets the host and the other tasks run. Returns whether the task was cancelled, which only cancellable tasks are.
            [DllImport(Root, EntryPoint = "[thread-yield]"), WasmImportLinkage]
            internal static extern int ThreadYield();

            // Set 0 takes the waitable out of its set.
            [DllImport(Root, EntryPoint = "[waitable-join]"), WasmImportLinkage]
            internal static extern void WaitableJoin(int waitable, int set);

            [DllImport(Root, EntryPoint = "[subtask-cancel]"), WasmImportLinkage]
            internal static extern int SubtaskCancel(int subtask);

            [DllImport(Root, EntryPoint = "[subtask-drop]"), WasmImportLinkage]
            internal static extern void SubtaskDrop(int subtask);

            // A value that the host keeps for each task.
            [DllImport(Root, EntryPoint = "[context-get-0]"), WasmImportLinkage]
            internal static extern int ContextGet();

            [DllImport(Root, EntryPoint = "[context-set-0]"), WasmImportLinkage]
            internal static extern void ContextSet(int value);

            // Ends the current task without a result, after the host cancelled it.
            [DllImport("[export]$root", EntryPoint = "[task-cancel]"), WasmImportLinkage]
            internal static extern void TaskCancel();

            // A stream without data, "stream<>". The readable end is in the low half of the result.
            [DllImport(Root, EntryPoint = "[stream-new-unit]"), WasmImportLinkage]
            internal static extern long StreamNew();

            [DllImport(Root, EntryPoint = "[async-lower][stream-read-unit]"), WasmImportLinkage]
            internal static extern int StreamRead(int stream, void* buffer, int count);

            [DllImport(Root, EntryPoint = "[async-lower][stream-write-unit]"), WasmImportLinkage]
            internal static extern int StreamWrite(int stream, void* buffer, int count);

            [DllImport(Root, EntryPoint = "[stream-cancel-read-unit]"), WasmImportLinkage]
            internal static extern int StreamCancelRead(int stream);

            [DllImport(Root, EntryPoint = "[stream-drop-readable-unit]"), WasmImportLinkage]
            internal static extern void StreamDropReadable(int stream);

            [DllImport(Root, EntryPoint = "[stream-drop-writable-unit]"), WasmImportLinkage]
            internal static extern void StreamDropWritable(int stream);

            [DllImport(MonotonicClock, EntryPoint = "[async-lower]wait-for"), WasmImportLinkage]
            internal static extern int WaitFor(long nanoseconds);
        }
#pragma warning restore SYSLIB1054
    }
}
