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
    internal static unsafe class WasiAsyncEventLoop
    {
        // The build integration always passes the value, so the compiler removes the event loop of the other version,
        // with its imports.
        [FeatureSwitchDefinition("System.Threading.WasiAsyncEventLoop.IsSupported")]
        internal static bool IsSupported => AppContext.TryGetSwitch("System.Threading.WasiAsyncEventLoop.IsSupported", out bool isSupported) && isSupported;

        // The set of all the waitables that the application waits for, created on first use.
        private static int s_waitableSet;
        private static readonly Dictionary<int, Waitable> s_waitables = new();
        private static Subtask? s_timer;

        // Turns the result of a call to an async import (its "[async-lower]" function) into a task. The memory of the
        // parameters and of the results has to stay valid until the task completes.
        internal static Task AwaitSubtask(int status, CancellationToken cancellationToken)
        {
            SubtaskState state = (SubtaskState)(status & 0xF);
            int handle = status >>> 4;
            if (state == SubtaskState.Returned)
            {
                // The call completed at once, and has no subtask.
                Debug.Assert(handle == 0);
                return Task.CompletedTask;
            }

            var subtask = new Subtask(handle);
            subtask.Register(cancellationToken);
            return subtask.Task;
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
            return s_timer.Task;
        }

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

        private static void RunUntilCompletedCore(Task task)
        {
            while (!task.IsCompleted)
            {
                ThreadPoolWorkQueue.Dispatch();
                if (!task.IsCompleted)
                {
                    // Only block when nothing is left to run. The work items that are left are not to starve the events
                    // either: Dispatch returns after a while even when there are more.
                    DeliverEvent(block: ThreadPool.PendingWorkItemCount == 0);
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
            if (code != WasiEvent.None && s_waitables.TryGetValue(payload[0], out Waitable? waitable))
            {
                waitable.OnEvent(code, payload[1]);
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
                Interop.WaitableJoin(Handle, 0);
                s_waitables.Remove(Handle);
            }
        }

        // The callee side of a call to an async import that has not returned yet.
        private sealed class Subtask : Waitable
        {
            private readonly TaskCompletionSource _completion = new();
            private CancellationToken _cancellationToken;
            private CancellationTokenRegistration _cancellationRegistration;
            private bool _completed;
            private bool _abandoned;

            internal Subtask(int handle)
                : base(handle)
            {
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

#pragma warning disable SYSLIB1054 // LibraryImport does not pass WasmImportLinkage on to the import that it generates.
        private static class Interop
        {
            // The built-in functions of the component model.
            private const string Root = "$root";

            // The module of an interface in a component import, see WasiPreview3.wit in the build integration.
            private const string MonotonicClock = "wasi:clocks/monotonic-clock@0.3.0";

            [DllImport(Root, EntryPoint = "[waitable-set-new]"), WasmImportLinkage]
            internal static extern int WaitableSetNew();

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

            [DllImport(MonotonicClock, EntryPoint = "[async-lower]wait-for"), WasmImportLinkage]
            internal static extern int WaitFor(long nanoseconds);
        }
#pragma warning restore SYSLIB1054
    }
}
