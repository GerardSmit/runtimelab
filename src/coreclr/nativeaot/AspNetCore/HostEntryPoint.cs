// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs Main of an application inside a call of its WebAssembly host, which hands in the requests afterwards. Main can wait
// for the end of the application, as "app.Run()" does, but the host has to get its thread back.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
#if TARGET_WASI
using Wasi.AspNetCore;
#endif

namespace NativeAot.AspNetCore
{
    internal static class HostEntryPoint
    {
        private static readonly TaskCompletionSource s_started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static bool s_stopped;

        // Whether the code belongs to Main or was started by it, in contrast to the code of the requests.
        private static readonly AsyncLocal<bool> s_isMain = new();
        // What Main waited for when its blocking wait was ended.
        private static Task? s_mainWait;
        private const string MainWaitMessage =
            "Main blocks the only thread of the WebAssembly application, whose host calls it for each request. Use await instead of a synchronous wait, such as 'await app.RunAsync()'.";

#if TARGET_WASI
        // On preview 3, Main can wait for its own work until the server has started.
        private static bool CanMainWait => WasiHttpServer.IsPreview3;
#else
        private static bool CanMainWait => false;
#endif

        public static bool IsServerStarted => s_started.Task.IsCompleted;

        public static void OnServerStarted() => s_started.TrySetResult();

        public static void OnServerStopped() => s_stopped = true;

        // Runs Main until it ends or has started the server. It can go on after that, waiting for the host to stop
        // (RunAsync). The result is the exit code of a Main that has ended.
        public static async Task<int> RunAsync(Func<Task<int>> entryPoint)
        {
            Task<int> main;
            if (RuntimeFeature.IsMultithreadingSupported)
            {
                // Main can block its own thread.
                main = Task.Factory.StartNew(entryPoint, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            }
            else
            {
                BlockingWaitHook(null) = OnBlockingWait;
                s_isMain.Value = true;
                main = entryPoint();
                s_isMain.Value = false;
            }

            await Task.WhenAny(main, s_started.Task);
            if (!main.IsCompleted)
            {
                _ = main.ContinueWith(static task => { if (!IsEndOfMainWait(task)) { Environment.FailFast("Main failed after it had started the server.", task.Exception!.InnerException); } },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return 0;
            }

            if (!IsEndOfMainWait(main))
            {
                return await main;
            }
            if (!IsServerStarted)
            {
                // Main waits for the start of the host, or for work before it, which goes on without Main.
                if (await Task.WhenAny(s_started.Task, s_mainWait!) == s_mainWait)
                {
                    await s_mainWait;
                    throw new InvalidOperationException(MainWaitMessage);
                }
            }
            return 0;
        }

        // "app.Run()" blocks until the host stops, which a call of the WebAssembly host cannot do. But the task it waits
        // for goes on without it, so the wait ends with an exception that leaves Main, and the application runs as with
        // "await app.RunAsync()". Nothing tells what Main waits for: when that completes before the host has stopped, it
        // was something else, and Main has not done the rest of its work.
        private static Action? OnBlockingWait(Task task)
        {
            if (!s_isMain.Value)
            {
                return null;
            }
            if (!CanMainWait || IsServerStarted)
            {
                EndMainWait(task);
            }
            return () =>
            {
                if (IsServerStarted)
                {
                    EndMainWait(task);
                }
            };
        }

        private static void EndMainWait(Task task)
        {
            s_mainWait ??= task;
            _ = task.ContinueWith(static _ =>
            {
                if (IsServerStarted && !s_stopped)
                {
                    Environment.FailFast(MainWaitMessage);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            // The exception that tools use to leave Main once the host is there. A catch block that logs fatal errors leaves it out.
            throw new HostAbortedException(MainWaitMessage);
        }

        private static bool IsEndOfMainWait(Task main) => s_mainWait is not null && main.Exception?.InnerException is HostAbortedException;

        [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_hook")]
        private static extern ref Func<Task, Action?>? BlockingWaitHook([UnsafeAccessorType("System.Threading.HostBlockingWait, System.Private.CoreLib")] object? type);
    }
}
