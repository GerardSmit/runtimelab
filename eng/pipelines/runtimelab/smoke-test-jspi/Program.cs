// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

// Blocking waits on the single-threaded browser runtime with "WasmEnableJspi": a wait suspends the WebAssembly stack
// and returns to the event loop, which runs the timers and thread pool work items that complete the task. Without
// JSPI these waits throw PlatformNotSupportedException.
internal static class Program
{
    private const int Pass = 100;

    private static int Main()
    {
        // A timer, which the event loop fires.
        Stopwatch watch = Stopwatch.StartNew();
        Task.Delay(20).Wait();
        Check(watch.ElapsedMilliseconds >= 15, $"Task.Delay(20).Wait() returned after {watch.ElapsedMilliseconds} ms");

        // A thread pool work item and its result.
        Check(Task.Run(() => 6 * 7).Result == 42, "Task.Run(...).Result");

        // An async method whose continuations run from the event loop.
        Check(SumLaterAsync(10).GetAwaiter().GetResult() == 45, "an async method waited for synchronously");

        // A timeout elapses before the task completes.
        TaskCompletionSource never = new();
        Check(!never.Task.Wait(30), "a wait with a timeout on a task that never completes");

        // A wait from a callback of the event loop (here a timer's continuation) while Main waits cannot suspend as
        // well. Main waits on a task that cannot run inline, so the callback runs on top of the suspended stack.
        bool nestedThrew = false;
        TaskCompletionSource callbackDone = new();
        Task.Delay(10).ContinueWith(_ =>
        {
            try
            {
                Task.Delay(1).Wait();
            }
            catch (PlatformNotSupportedException)
            {
                nestedThrew = true;
            }
            callbackDone.SetResult();
        }, TaskContinuationOptions.ExecuteSynchronously);
        callbackDone.Task.Wait();
        Check(nestedThrew, "a nested blocking wait must throw");

        Console.WriteLine("PASSED");
        return Pass;
    }

    private static async Task<int> SumLaterAsync(int count)
    {
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            await Task.Yield();
            sum += i;
        }
        return sum;
    }

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            Console.WriteLine($"FAILED: {what}");
            Environment.Exit(1);
        }
    }
}
