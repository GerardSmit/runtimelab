// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Threading.Tasks;

namespace System.Threading
{
    // The part of the event loop for applications without threads: timers, and waits that run the loop on top of the code
    // that waits. WasiAsyncEventLoop.Threads.cs is the one for applications with threads.
    internal static unsafe partial class WasiAsyncEventLoop
    {
        private static Subtask? s_timer;
        private static long s_timerStart;
        private static ulong s_timerDuration;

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
            if (HostBlockingWait.IsSupported && HostBlockingWait.OnWait(task, millisecondsTimeout) is Action onTurn)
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
    }
}
