// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace System.Net.Sockets
{
    // NAOT-LLVM: replaces "SocketAsyncEngine.Wasi.cs", which reads the socket structures of wasi-libc. Their layout differs
    // between the versions of the WASI SDK that an application can link with, so this one asks wasi-libc for the pollables
    // (pal_networking_wasi_pollables.c).
    //
    // A TCP socket of preview 3 (WasiPreview3Socket) has no pollables: it tells its context itself, through QueueEvents.
    // TODO-LLVM: replaces the upstream engine; remove once wasi-libc exposes the pollables of a socket, or upstream supports
    // a later WASI SDK. See issue #709.
    internal sealed unsafe class SocketAsyncEngine
    {
        internal const bool InlineSocketCompletionsEnabled = true;

        // Completions are always inlined on WASI, there is nothing to track.
        internal static void OnInlineCompletionsOverride() { }

        private static readonly SocketAsyncEngine s_engine = new SocketAsyncEngine();

        public static bool TryRegisterSocket(IntPtr socketHandle, SocketAsyncContext context, out SocketAsyncEngine? engine, out Interop.Error error)
        {
            engine = s_engine;
            error = Interop.Error.SUCCESS;

            if (WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socketHandle, out WasiPreview3Socket? socket))
            {
                socket.Register(context);
                return true;
            }

            RegisterWasiPollHook(context, BeforePollHook, HandleSocketEvent, context.unregisterPollHook.Token);

            return true;
        }

        // The operations run in a work item: the completion that calls this is in the middle of the event loop. A closure and
        // not a tuple as the state: the equality of a tuple would link the type loader into the application.
        internal static void QueueEvents(SocketAsyncContext context, Interop.Sys.SocketEvents events)
        {
#if FEATURE_WASM_COOPERATIVE_THREADS
            // The code that gets the result of a receive can block, which must not hold up a send.
            if (events == (Interop.Sys.SocketEvents.Read | Interop.Sys.SocketEvents.Write))
            {
                QueueEvents(context, Interop.Sys.SocketEvents.Write);
                events = Interop.Sys.SocketEvents.Read;
            }
#endif
            ThreadPool.UnsafeQueueUserWorkItem(_ => HandleEvents(context, events), null);
        }

        public static void UnregisterSocket(SocketAsyncContext context)
        {
            context.unregisterPollHook.Cancel();
        }

        private static IList<int> BeforePollHook(object? state)
        {
            var context = (SocketAsyncContext)state!;
            if (context._socket.IsClosed)
            {
                return [];
            }

            // Only wait for what has a pending operation. An idle socket is almost always writable, and a listener with a
            // queued connection always readable, so waiting for those would keep the event loop from ever blocking. The
            // hook runs before every poll, so operations enqueued later are picked up on the next iteration.
            bool read = context.IsReadWaiting;
            bool write = context.IsWriteWaiting;
            if (!read && !write)
            {
                return [];
            }

            const int Capacity = 4;
            int* handles = stackalloc int[Capacity];
            int count;
            int isReady;
            IntPtr socketHandle = context._socket.DangerousGetHandle();
            Interop.Error error = Interop.Sys.WasiGetSocketPollables(socketHandle, read ? 1 : 0, write ? 1 : 0, handles, Capacity, &count, &isReady);
            if (error != Interop.Error.SUCCESS)
            {
                Environment.FailFast("Can't get the pollables of socket handle " + socketHandle + ": " + error);
            }

            if (isReady != 0)
            {
                // Not in the hook, which runs in the middle of the event loop's check of its pollables: a continuation
                // which waits for a pollable there would be lost. The work item also keeps the next check from blocking.
                ThreadPool.UnsafeQueueUserWorkItem(HandleSocketEvent, context);
                return [];
            }

            return new ReadOnlySpan<int>(handles, count).ToArray();
        }

        private static void HandleSocketEvent(object? state) =>
            HandleEvents((SocketAsyncContext)state!, Interop.Sys.SocketEvents.Write | Interop.Sys.SocketEvents.Read);

        private static void HandleEvents(SocketAsyncContext context, Interop.Sys.SocketEvents events)
        {
            try
            {
                using (ExecutionContext.SuppressFlow())
                {
                    context.HandleEventsInline(events);
                }
            }
            catch (Exception e)
            {
                Environment.FailFast("Exception thrown from SocketAsyncEngine event loop: " + e.ToString(), e);
            }
        }

        private static void RegisterWasiPollHook(object? state, Func<object?, IList<int>> beforePollHook, Action<object?> onResolveCallback, CancellationToken cancellationToken)
        {
            CallRegisterWasiPollHook((Thread)null!, state, beforePollHook, onResolveCallback, cancellationToken);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "RegisterWasiPollHook")]
            static extern void CallRegisterWasiPollHook(Thread t, object? state, Func<object?, IList<int>> beforePollHook, Action<object?> onResolveCallback, CancellationToken cancellationToken);
        }
    }
}
