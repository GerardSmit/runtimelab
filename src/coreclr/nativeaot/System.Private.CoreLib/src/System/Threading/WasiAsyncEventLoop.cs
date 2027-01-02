// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace System.Threading
{
    // The event loop of WASI preview 3 applications (WasiVersion=p3), on the async support of the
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
#if FEATURE_WASM_COOPERATIVE_THREADS
            return AwaitCopy(read(), handle, cancel, cancellationToken);
#else
            // A synchronous export ends before the read does, and is not allowed to cancel it.
            int status = CopyBlocked;
            if (s_canWait && (status = read()) != CopyBlocked)
            {
                return Task.FromResult(status);
            }

            var copy = new Copy(handle, cancel, read, isStarted: s_canWait);
            copy.Register(cancellationToken);
            return copy.Task;
#endif
        }

        // Cancels the read or write that the end of a stream or future waits for, if there is one.
        internal static void CancelCopy(int handle)
        {
            if (s_waitables.TryGetValue(handle, out Waitable? waitable))
            {
                ((Copy)waitable).Cancel();
            }
#if !FEATURE_WASM_COOPERATIVE_THREADS
            else if (s_stoppedReads.TryGetValue(handle, out Copy? copy))
            {
                copy.Cancel();
            }
#endif
        }

        internal enum CopyState
        {
            Completed = 0,
            Dropped = 1,
            Cancelled = 2,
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
#if FEATURE_WASM_COOPERATIVE_THREADS
                EnsureEventLoopThread();
#endif
            }

            // A waitable has to leave the set before it is cancelled or dropped.
            protected void Leave()
            {
#if !FEATURE_WASM_COOPERATIVE_THREADS
                OnWaitableLeaving();
#endif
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

#if FEATURE_WASM_COOPERATIVE_THREADS
                _completed = true; // Other threads run during the wait below.
#endif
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
#if FEATURE_WASM_COOPERATIVE_THREADS
                CompleteLater(ref _completed, () => Complete(state));
#else
                Complete(state);
#endif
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
            private CancellationTokenRegistration _cancellationRegistration;
            private bool _completed;
#if FEATURE_WASM_COOPERATIVE_THREADS

            internal Copy(int handle, Func<int, int> cancel)
                : base(handle)
            {
                _cancel = cancel;
                Join();
            }
#else
            // Starts a read again; null for one that does not depend on its export.
            private readonly Func<int>? _read;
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
#endif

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
#if FEATURE_WASM_COOPERATIVE_THREADS
                CompleteLater(ref _completed, () => Complete(payload));
#else
                Complete(payload);
#endif
            }

            internal void Cancel()
            {
                if (_completed)
                {
                    return;
                }
#if !FEATURE_WASM_COOPERATIVE_THREADS
                if (_stopped)
                {
                    s_stoppedReads.Remove(Handle);
                    Complete(_stoppedResult);
                    return;
                }
#endif

#if FEATURE_WASM_COOPERATIVE_THREADS
                _completed = true; // See Subtask.Cancel.
#endif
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
