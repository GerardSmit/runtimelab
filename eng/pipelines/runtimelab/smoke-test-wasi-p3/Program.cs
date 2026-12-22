// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Text;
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

    // How code that is not an async Main, such as an export, runs the event loop of upstream .NET.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "PollWasiEventLoopUntilResolved")]
    private static extern T PollWasiEventLoopUntilResolved<T>(Thread? thread, Task<T> mainTask);

    private static async Task<int> Main(string[] args)
    {
        if (args is ["stdin"])
        {
            return await TestStdin();
        }

        await TestDelay();
        await TestTimers();
        await TestThreadPool();
        await TestAsyncImports();
        await TestCancelledImport();
        await TestExceptions();
        await TestStreams();
        TestBlockingWaits();
        // The same from a continuation, which the event loop runs.
        await Task.Yield();
        TestBlockingWaits();

        Console.WriteLine("PASSED");
        // The host reports the exit code itself on preview 3.
        return Pass;
    }

    // The script that runs this (run-stdin.mjs) only writes to the input after it has read "TIMER".
    private static async Task<int> TestStdin()
    {
        Task<string?> line = Console.In.ReadLineAsync();
        await Task.Delay(50);
        Check(!line.IsCompleted, "ReadLineAsync completed without input");
        Console.WriteLine("TIMER");
        Check(await line == "hello", "ReadLineAsync");
        // The synchronous functions read the same input.
        Check(Console.ReadLine() == "second line", "ReadLine");
        Check(Console.In.ReadToEnd() == "last", "ReadToEnd");
        Check(Console.OpenStandardInput().Read(new byte[10], 0, 10) == 0, "The end of the input");
        Console.WriteLine("PASSED");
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

    // The functions for the stream and the future in the type of "write-via-stream". The test also uses them for a stream
    // within the component.
    private static class StdOut
    {
        private const string Interface = "wasi:cli/stdout@0.3.0";

        [DllImport(Interface, EntryPoint = "write-via-stream"), WasmImportLinkage]
        internal static extern int WriteViaStream(int data);

        // The readable end is in the low half of the result, the writable end in the high half.
        [DllImport(Interface, EntryPoint = "[stream-new-0]write-via-stream"), WasmImportLinkage]
        internal static extern long StreamNew();
        [DllImport(Interface, EntryPoint = "[async-lower][stream-read-0]write-via-stream"), WasmImportLinkage]
        internal static extern int StreamRead(int stream, nint buffer, int count);
        [DllImport(Interface, EntryPoint = "[async-lower][stream-write-0]write-via-stream"), WasmImportLinkage]
        internal static extern int StreamWrite(int stream, nint buffer, int count);
        [DllImport(Interface, EntryPoint = "[stream-cancel-read-0]write-via-stream"), WasmImportLinkage]
        internal static extern int StreamCancelRead(int stream);
        [DllImport(Interface, EntryPoint = "[stream-cancel-write-0]write-via-stream"), WasmImportLinkage]
        internal static extern int StreamCancelWrite(int stream);
        [DllImport(Interface, EntryPoint = "[stream-drop-readable-0]write-via-stream"), WasmImportLinkage]
        internal static extern void StreamDropReadable(int stream);
        [DllImport(Interface, EntryPoint = "[stream-drop-writable-0]write-via-stream"), WasmImportLinkage]
        internal static extern void StreamDropWritable(int stream);

        [DllImport(Interface, EntryPoint = "[async-lower][future-read-1]write-via-stream"), WasmImportLinkage]
        internal static extern int FutureRead(int future, nint buffer);
        [DllImport(Interface, EntryPoint = "[future-cancel-read-1]write-via-stream"), WasmImportLinkage]
        internal static extern int FutureCancelRead(int future);
        [DllImport(Interface, EntryPoint = "[future-drop-readable-1]write-via-stream"), WasmImportLinkage]
        internal static extern void FutureDropReadable(int future);
    }

    private static (Stream Reader, Stream Writer) CreatePipe()
    {
        long ends = StdOut.StreamNew();
        return (WasiAsync.OpenRead((int)ends, StdOut.StreamRead, StdOut.StreamCancelRead, StdOut.StreamDropReadable),
            WasiAsync.OpenWrite((int)(ends >> 32), StdOut.StreamWrite, StdOut.StreamCancelWrite, StdOut.StreamDropWritable));
    }

    private static async Task TestStreams()
    {
        // Reads that are smaller and larger than the write, and the end of the stream.
        (Stream reader, Stream writer) = CreatePipe();
        byte[] data = new byte[100];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)i;
        }
        ValueTask write = writer.WriteAsync(data);
        Check(!write.IsCompleted, "A write completed without a reader");
        byte[] buffer = new byte[256];
        Check(await reader.ReadAsync(buffer.AsMemory(0, 30)) == 30, "The first partial read");
        Check(await reader.ReadAsync(buffer.AsMemory(30)) == 70, "The second partial read");
        await write;
        Check(buffer.AsSpan(0, 100).SequenceEqual(data), "The stream changed the data");

        // A read that waits for the write.
        ValueTask<int> pending = reader.ReadAsync(buffer);
        Check(!pending.IsCompleted, "A read completed without a writer");
        await writer.WriteAsync(data.AsMemory(0, 5));
        Check(await pending == 5, "The read that waited");

        // Cancelling a read leaves the stream usable.
        using (var source = new CancellationTokenSource(20))
        {
            try
            {
                int count = await reader.ReadAsync(buffer, source.Token);
                Check(false, $"A cancelled read returned {count} bytes");
            }
            catch (OperationCanceledException e)
            {
                Check(e.CancellationToken == source.Token, "The token of the cancelled read");
            }
        }
        pending = reader.ReadAsync(buffer);
        await writer.WriteAsync(data.AsMemory(0, 7));
        Check(await pending == 7, "The read after the cancelled one");

        // The end of the stream ends a read that waits, and the ones after it.
        pending = reader.ReadAsync(buffer);
        writer.Dispose();
        Check(await pending == 0 && await reader.ReadAsync(buffer) == 0, "The end of the stream");
        reader.Dispose();

        // The writer finds out that the reader is gone.
        (reader, writer) = CreatePipe();
        write = writer.WriteAsync(data);
        reader.Dispose();
        try
        {
            await write;
            Check(false, "A write without a reader completed");
        }
        catch (IOException)
        {
        }
        writer.Dispose();

        // Disposing a stream ends its own read.
        (reader, writer) = CreatePipe();
        pending = reader.ReadAsync(buffer);
        reader.Dispose();
        try
        {
            await pending;
            Check(false, "A read of a disposed stream completed");
        }
        catch (ObjectDisposedException)
        {
        }
        writer.Dispose();

        // A stream and a future with the host.
        long ends = StdOut.StreamNew();
        int result = StdOut.WriteViaStream((int)ends);
        using (Stream output = WasiAsync.OpenWrite((int)(ends >> 32), StdOut.StreamWrite, StdOut.StreamCancelWrite, StdOut.StreamDropWritable))
        {
            await output.WriteAsync(Encoding.UTF8.GetBytes("Written through a component model stream\n"));
        }
        // result<_, error-code>: the discriminant, and the error.
        byte failed = await WasiAsync.ReadFuture(result, 2, Marshal.ReadByte, StdOut.FutureRead, StdOut.FutureCancelRead, StdOut.FutureDropReadable);
        Check(failed == 0, "Writing to standard output failed");
        Console.WriteLine("Streams: OK");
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
        Check(PollWasiEventLoopUntilResolved(null, GetValue()) == 5, "PollWasiEventLoopUntilResolved");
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

        // Synchronous reads and writes of a stream.
        (Stream reader, Stream writer) = CreatePipe();
        Task writing = Task.Run(async () =>
        {
            await Task.Delay(5);
            await writer.WriteAsync(new byte[10]);
            writer.Dispose();
        });
        Check(reader.Read(new byte[20], 0, 20) == 10 && reader.Read(new byte[20], 0, 20) == 0, "Synchronous reads of a stream");
        reader.Dispose();
        writing.Wait();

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
