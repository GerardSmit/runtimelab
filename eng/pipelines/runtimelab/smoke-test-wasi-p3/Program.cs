// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Threading;
using System.Threading.Tasks;

// Tests an application for WASI preview 3 (WasiVersion=p3): the event loop runs on the waitable sets of the component
// model, and calls to async imports are awaited as tasks.
internal static class Program
{
    private const int Pass = 100;
    private const string MonotonicClock = "wasi:clocks/monotonic-clock@0.3.0";

    [DllImport(MonotonicClock, EntryPoint = "now"), WasmImportLinkage]
    private static extern ulong Now();

    // An async function with the async ABI: it returns the state of the call and the handle of its subtask.
    [DllImport(MonotonicClock, EntryPoint = "[async-lower]wait-until"), WasmImportLinkage]
    private static extern int WaitUntil(ulong when);

    private static async Task<int> Main()
    {
        await TestDelay();
        await TestTimers();
        await TestThreadPool();
        await TestAsyncImports();
        await TestCancelledImport();
        await TestExceptions();
        TestBlockingWaits();
        // The same from a continuation, which the event loop runs.
        await Task.Yield();
        TestBlockingWaits();

        Console.WriteLine("PASSED");
        // The host reports the exit code itself on preview 3.
        return Pass;
    }

    private static async Task TestDelay()
    {
        long start = Stopwatch.GetTimestamp();
        await Task.Delay(50);
        Check(Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(45), "Task.Delay completed too early");

        // A shorter delay replaces the wait for a longer one.
        var order = new List<int>();
        async Task Add(int milliseconds)
        {
            await Task.Delay(milliseconds);
            order.Add(milliseconds);
        }
        await Task.WhenAll(Add(150), Add(50), Add(100));
        Check(order is [50, 100, 150], $"Delays completed in the order {string.Join(", ", order)}");

        using var source = new CancellationTokenSource(50);
        try
        {
            await Task.Delay(Timeout.Infinite, source.Token);
            Check(false, "A cancelled delay completed");
        }
        catch (OperationCanceledException)
        {
        }
        Console.WriteLine("Delays: OK");
    }

    private static async Task TestTimers()
    {
        var done = new TaskCompletionSource();
        int ticks = 0;
        using (new Timer(_ => { if (++ticks == 3) done.TrySetResult(); }, null, 10, 10))
        {
            await done.Task;
        }

        using var periodic = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        for (int i = 0; i < 3; i++)
        {
            Check(await periodic.WaitForNextTickAsync(), "PeriodicTimer stopped");
        }
        Console.WriteLine("Timers: OK");
    }

    private static async Task TestThreadPool()
    {
        int sum = 0;
        var tasks = new Task[100];
        for (int i = 0; i < tasks.Length; i++)
        {
            int value = i;
            tasks[i] = Task.Run(async () =>
            {
                await Task.Yield();
                sum += value;
            });
        }
        await Task.WhenAll(tasks);
        Check(sum == 4950, $"The work items added up to {sum}");

        // Work that never leaves the queue empty must not keep events from being delivered.
        Task delay = Task.Delay(50);
        while (!delay.IsCompleted)
        {
            await Task.Yield();
        }
        Console.WriteLine("Thread pool: OK");
    }

    private static async Task TestAsyncImports()
    {
        const ulong Millisecond = 1_000_000;
        ulong start = Now();
        Task longer = WasiAsync.FromSubtask(WaitUntil(start + 200 * Millisecond));
        Task shorter = WasiAsync.FromSubtask(WaitUntil(start + 100 * Millisecond));
        Check(!longer.IsCompleted && !shorter.IsCompleted, "An async import completed at once");

        Check(await Task.WhenAny(longer, shorter) == shorter, "The longer wait completed first");
        Check(!longer.IsCompleted, "Both waits completed together");
        await longer;
        ulong elapsed = (Now() - start) / Millisecond;
        // Together they take as long as the longer one: they run at the same time.
        Check(elapsed is >= 200 and < 300, $"Two concurrent waits took {elapsed} ms");

        // A call that has nothing to wait for returns at once, without a subtask.
        await WasiAsync.FromSubtask(WaitUntil(0));
        Console.WriteLine("Async imports: OK");
    }

    private static async Task TestCancelledImport()
    {
        long start = Stopwatch.GetTimestamp();
        using var source = new CancellationTokenSource();
        Task wait = WasiAsync.FromSubtask(WaitUntil(Now() + 60_000_000_000), source.Token);
        source.CancelAfter(20);
        try
        {
            await wait;
            Check(false, "A cancelled call completed");
        }
        catch (OperationCanceledException e)
        {
            Check(e.CancellationToken == source.Token, "Cancelled with another token");
        }

        // A token that is cancelled before the call.
        Task cancelled = WasiAsync.FromSubtask(WaitUntil(Now() + 60_000_000_000), source.Token);
        Check(cancelled.IsCanceled, "A cancelled token did not cancel the call");
        Check(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10), "The cancellation waited for the call");
        Console.WriteLine("Cancelled imports: OK");
    }

    private static async Task TestExceptions()
    {
        static async Task Throw()
        {
            await Task.Delay(1);
            throw new InvalidOperationException("expected");
        }

        try
        {
            await Throw();
            Check(false, "No exception");
        }
        catch (InvalidOperationException e) when (e.Message == "expected")
        {
        }
        Console.WriteLine("Exceptions: OK");
    }

    // Blocking waits run the event loop until they end.
    private static void TestBlockingWaits()
    {
        var local = new AsyncLocal<int> { Value = 42 };

        long start = Stopwatch.GetTimestamp();
        Task.Delay(50).Wait();
        Check(Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(45), "The blocking wait ended too early");

        static async Task<int> GetValue()
        {
            await Task.Delay(1);
            await Task.Yield();
            return 5;
        }
        Check(GetValue().Result == 5, "Task.Result");
        Check(GetValue().GetAwaiter().GetResult() == 5, "GetAwaiter().GetResult()");
        Task.WaitAll(GetValue(), Task.Delay(10));
        Task[] any = [Task.Delay(10_000), Task.Delay(10)];
        Check(Task.WaitAny(any) == 1, "Task.WaitAny");

        // A wait inside a work item that another wait runs.
        Check(Task.Run(() => Task.Run(() => GetValue().Result).Result).Result == 5, "Nested waits");

        // Timeout and cancellation.
        Check(!Task.Delay(10_000).Wait(20), "The timeout did not end the wait");
        using (var source = new CancellationTokenSource(20))
        {
            try
            {
                Task.Delay(10_000).Wait(source.Token);
                Check(false, "The cancelled wait completed");
            }
            catch (OperationCanceledException)
            {
            }
        }

        try
        {
            Task.Run(async () => { await Task.Yield(); throw new InvalidOperationException("expected"); }).Wait();
            Check(false, "No exception");
        }
        catch (AggregateException e) when (e.InnerException is InvalidOperationException)
        {
        }

        using (var mres = new ManualResetEventSlim())
        {
            Check(!mres.Wait(10), "ManualResetEventSlim timeout");
            _ = Task.Delay(10).ContinueWith(_ => mres.Set());
            mres.Wait();
        }

        using (var semaphore = new SemaphoreSlim(0))
        {
            Check(!semaphore.Wait(10), "SemaphoreSlim timeout");
            _ = Task.Delay(10).ContinueWith(_ => semaphore.Release());
            semaphore.Wait();
            Check(semaphore.CurrentCount == 0, "SemaphoreSlim count");
        }

        Check(local.Value == 42, "A blocking wait lost the ExecutionContext");
        Console.WriteLine("Blocking waits: OK");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
