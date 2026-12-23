// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Test.Streams;

// Tests the generated bindings of async functions, streams and futures with another component (Peer.cs).
internal static class Client
{
    // The end of the heap of the C library.
    [DllImport("*", EntryPoint = "sbrk")]
    private static extern nint Sbrk(nint increment);

    private static async Task<int> Main()
    {
        await TestBytes();
        await TestItems();
        await TestNumbers();
        await TestFutures();
        await TestOutlivingReads();
        await TestResources();
        await TestUnusedResults();
        await TestPartialEnumeration();
        await TestFailures();
        await TestCancellation();
        // The task never completes, which does not keep the component from ending.
        _ = Peer.Silence();
        Console.WriteLine("PASSED");
        return 100;
    }

    private static async Task TestBytes()
    {
        // More than fits into one read, and two calls at the same time.
        string text = string.Concat(Enumerable.Range(0, 20000).Select(i => $"line {i}\n"));
        async Task<(string, TestStream)> Convert(string value)
        {
            TestStream source = new TestStream(Encoding.UTF8.GetBytes(value));
            using StreamReader reader = new StreamReader(await Peer.UpperAsync(source));
            return (await reader.ReadToEndAsync(), source);
        }
        (string, TestStream)[] results = await Task.WhenAll(Convert(text), Convert("short"), Convert(""));
        Check(results[0].Item1 == text.ToUpperInvariant() && results[1].Item1 == "SHORT" && results[2].Item1 == "", "The converted text");
        await Until(() => results.All(result => result.Item2.IsDisposed), "The sources were not disposed");
        Console.WriteLine("Streams of bytes: OK");
    }

    private static async Task TestItems()
    {
        (IAsyncEnumerable<Peer.Item> items, Task<uint> count) = await Peer.ItemsAsync(100);
        uint number = 0;
        await foreach (Peer.Item item in items)
        {
            Check(item.Number == number && item.Name == $"item {number}" && item.Tags is ["tag", { Length: 100 }], $"The item {number}");
            number++;
        }
        Check(number == 100 && await count == 100, $"{number} items");
        try
        {
            await foreach (Peer.Item item in items) { }
            Check(false, "A stream was enumerated twice");
        }
        catch (InvalidOperationException)
        {
        }

        (items, count) = await Peer.ItemsAsync(101);
        await foreach (Peer.Item item in items)
        {
            Check(false, "An item that is not there");
        }
        await Throws(count, Peer.Problem.NotFound);

        bool isDisposed = false;
        async IAsyncEnumerable<Peer.Item> Create(int length)
        {
            try
            {
                for (int i = 0; i < length; i++)
                {
                    await Task.Yield();
                    yield return new Peer.Item($"mine {i}", ["a", "b"], (ulong)i);
                }
            }
            finally
            {
                isDisposed = true;
            }
        }
        Check(await Peer.CollectAsync(Create(3)) is ["mine 0 0 a,b", "mine 1 1 a,b", "mine 2 2 a,b"], "The items that were passed on");
        Check(isDisposed, "The source of the items was not disposed");
        await Throws(Peer.CollectAsync(Create(0)), Peer.Problem.Refused);
        Console.WriteLine("Streams of items: OK");
    }

    // Numbers that are ready are written together.
    private static async Task TestNumbers()
    {
        bool isDisposed = false;
        async IAsyncEnumerable<uint> Create(uint count, uint pause)
        {
            try
            {
                for (uint i = 1; i <= count; i++)
                {
                    if (i % pause == 0)
                    {
                        await Task.Yield();
                    }
                    yield return i;
                }
            }
            finally
            {
                isDisposed = true;
            }
        }
        foreach (uint pause in new uint[] { 1, 7, 300, uint.MaxValue })
        {
            foreach (uint count in new uint[] { 0, 1, 255, 256, 257, 10000 })
            {
                Check(await Peer.SumAsync(Create(count, pause), uint.MaxValue) == (ulong)count * (count + 1) / 2, $"The sum of {count} numbers");
            }
        }
        // The reader stops in the middle of a write.
        isDisposed = false;
        Check(await Peer.SumAsync(Create(uint.MaxValue, uint.MaxValue), 300) == 300 * 301 / 2, "The sum of the first numbers");
        await Until(() => isDisposed, "The source of the numbers was not disposed");
        Console.WriteLine("Streams of numbers: OK");
    }

    private static async Task TestFutures()
    {
        static async Task<string> Later(string? value)
        {
            await Task.Delay(5);
            return value ?? throw new WitException<Peer.Problem>(Peer.Problem.Refused);
        }
        Check(await Peer.Version() == "1.0", "The future of a function that is not async");
        Check(await Peer.DescribeAsync(Task.FromResult("now"), Task.CompletedTask) == "now", "A completed task");
        Check(await Peer.DescribeAsync(Later("later"), Task.Delay(20)) == "later", "A task that completes later");
        Check(await Peer.DescribeAsync(Later(null), Task.Delay(1)) == "Refused", "A task that fails");
        Console.WriteLine("Futures: OK");
    }

    // Reads that go on when the export that started them has returned, for which the host needs an export that runs.
    private static async Task TestOutlivingReads()
    {
        // When the values come: while the next export waits for them, when no export of the peer runs, and together with the
        // end of the export that reads them.
        foreach (int order in new[] { 0, 1, 2, 3 })
        {
            TaskCompletionSource<string> value = new TaskCompletionSource<string>();
            TaskCompletionSource<uint> number = new TaskCompletionSource<uint>();
            TaskCompletionSource<string> second = new TaskCompletionSource<string>();
            TaskCompletionSource source = new TaskCompletionSource();
            TaskCompletionSource until = new TaskCompletionSource();
            async IAsyncEnumerable<Peer.Item> CreateItems()
            {
                yield return new Peer.Item("one", [], 1);
                await source.Task;
                yield return new Peer.Item("two", ["a tag"], 2);
                await Task.Yield();
                // More than one write takes.
                for (int i = 0; i < 100; i++)
                {
                    yield return new Peer.Item($"{i}", ["a tag", "another"], 3);
                }
            }
            async IAsyncEnumerable<uint> CreateNumbers()
            {
                yield return 1;
                await source.Task;
                for (uint i = 2; i <= 1000; i++)
                {
                    yield return i;
                }
            }
            void Complete()
            {
                value.SetResult("first value");
                number.SetResult(12);
                second.SetResult("second value");
                source.SetResult();
            }

            Task remember = Peer.RememberAsync(value.Task, number.Task, CreateItems(), CreateNumbers(), until.Task);
            Peer.RememberValue(second.Task);
            await Task.Delay(5);
            if (order == 2)
            {
                until.SetResult();
                Complete();
            }
            else if (order == 3)
            {
                Complete();
                until.SetResult();
            }
            else
            {
                until.SetResult();
            }
            await remember;
            Task<string[]>? recall = order == 0 ? Peer.RecallAsync() : null;
            if (order < 2)
            {
                // Other exports that start and end meanwhile.
                Check(await Peer.DescribeAsync(Task.FromResult("text"), Task.Delay(1)) == "text", "A call in between");
                Complete();
                await Task.Delay(5);
            }
            string[] values = await (recall ?? Peer.RecallAsync());
            Check(values.SequenceEqual(["first value", "12", $"one;two;{string.Concat(Enumerable.Range(0, 100).Select(i => $"{i};"))}", "500500", "second value"]), $"Values that came after the call ({order}): {string.Join(", ", values)}");
        }

        // Nobody looks at the values, and no other export runs before they are there.
        for (int i = 0; i < 20; i++)
        {
            TaskCompletionSource<string> value = new TaskCompletionSource<string>();
            Peer.RememberValue(value.Task);
            value.SetResult($"value {i}");
            await Task.Yield();
        }
        Check((await Peer.RecallAsync()).Length == 20, "The values of synchronous calls");
        Console.WriteLine("Reads that outlive their call: OK");
    }

    private static async Task TestResources()
    {
        uint sum = 0;
        await foreach (Peer.Token token in await Peer.TokensAsync(10))
        {
            using (token)
            {
                sum += token.Id();
            }
            if (sum >= 6)
            {
                break;
            }
        }
        Check(sum == 6, "The resources in a stream");
        // Those that were not enumerated, and one that the peer could not write anymore.
        await Until(() => Peer.State().LiveTokens == 0, "Resources are left");
        Console.WriteLine("Streams of resources: OK");
    }

    // Results that nobody looks at. Their handles are dropped once they are garbage, which disposes the source of the peer.
    private static async Task TestUnusedResults()
    {
        uint disposed = Peer.State().DisposedSources;
        await IgnoreResults();
        await Until(() => Peer.State().DisposedSources == disposed + 21, "Streams that nobody reads are still open");

        // But not when only their own completion is waited for.
        Task<string> waiting = Wait();
        for (int i = 0; i < 5; i++)
        {
            Collect();
            await Task.Delay(5);
        }
        Check(await waiting == "5", "A task that is awaited got lost");
        Console.WriteLine("Unused results: OK");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task IgnoreResults()
        {
            for (int i = 0; i < 10; i++)
            {
                _ = await Peer.ItemsAsync(5);
                // The future fails.
                _ = await Peer.ItemsAsync(1000);
                _ = Peer.Silence();
            }
            (IAsyncEnumerable<Peer.Item> items, _) = await Peer.ItemsAsync(1);
            items.GetAsyncEnumerator();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task<string> Wait()
        {
            await Task.Yield();
            return (await (await Peer.ItemsAsync(5)).Item2).ToString();
        }
    }

    private static async Task TestPartialEnumeration()
    {
        // A read gets several items, each with 3 strings. The heap must not grow by the ones that are not enumerated.
        nint heap = 0;
        for (int i = 0; i < 3000; i++)
        {
            if (i == 500)
            {
                heap = Sbrk(0);
            }
            (IAsyncEnumerable<Peer.Item> items, _) = await Peer.ItemsAsync(100);
            await foreach (Peer.Item item in items)
            {
                break;
            }
            if (i % 100 == 0)
            {
                Collect();
            }
        }
        nint growth = Sbrk(0) - heap;
        Console.WriteLine($"The heap grew by {growth / 1024} KB");
        Check(growth < 1024 * 1024, "Items that were not enumerated leak");
        Console.WriteLine("Partial enumeration: OK");
    }

    // The other side only sees the end of a stream whose source fails. The exceptions go to the standard error of the
    // component with the source, which the script looks at.
    private static async Task TestFailures()
    {
        using (StreamReader reader = new StreamReader(await Peer.BrokenAsync()))
        {
            Check(await reader.ReadToEndAsync() == "start", "The stream of a broken source");
        }

        static async IAsyncEnumerable<Peer.Item> Create()
        {
            yield return new Peer.Item("first", [], 1);
            await Task.Yield();
            yield return new Peer.Item("second", [], 2);
            throw new InvalidOperationException("The source of the client is broken");
        }
        Check(await Peer.CollectAsync(Create()) is ["first 1 ", "second 2 "], "The items of a broken source");
        Console.WriteLine("Failures: OK");
    }

    private static async Task TestCancellation()
    {
        uint cancelled = Peer.State().CancelledCalls;
        // Has data for the first read, and then waits for more, with and without support for a token.
        foreach (bool supportsToken in new[] { true, false })
        {
            TestStream source = new TestStream(new byte[5]) { HasEnd = false, SupportsToken = supportsToken };
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            Task<uint> call = Peer.HangAsync("some name", source, cancellation.Token);
            await Task.Delay(30);
            Check(!call.IsCompleted && !source.IsDisposed, "The call ended early");
            cancellation.Cancel();
            try
            {
                await call;
                Check(false, "A cancelled call returned");
            }
            catch (OperationCanceledException exception)
            {
                Check(exception.CancellationToken == cancellation.Token, "The token of the cancelled call");
            }
            Check(Peer.State().CancelledCalls == ++cancelled, "The peer did not see the cancellation");
            await Until(() => source.IsDisposed, "The copy went on after the call was cancelled");
        }

        // Before the call starts.
        TestStream unused = new TestStream(new byte[5]) { HasEnd = false };
        Check(Peer.HangAsync("", unused, new CancellationToken(true)).IsCanceled, "A cancelled token did not cancel the call");
        await Until(() => unused.IsDisposed, "The source of a call that was cancelled at once");
        Console.WriteLine("Cancellation: OK");
    }

    private static async Task Throws<T>(Task<T> task, Peer.Problem problem)
    {
        try
        {
            await task;
            Check(false, $"No error instead of {problem}");
        }
        catch (WitException<Peer.Problem> exception)
        {
            Check(exception.Error == problem, $"{exception.Error} instead of {problem}");
        }
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            Collect();
            await Task.Delay(10);
        }
        Check(condition(), message);
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private sealed class TestStream(byte[] data) : MemoryStream(data)
    {
        public bool HasEnd { get; init; } = true;
        public bool SupportsToken { get; init; } = true;
        public bool IsDisposed { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = Read(buffer.Span);
            if (count == 0 && !HasEnd)
            {
                await Task.Delay(Timeout.Infinite, SupportsToken ? cancellationToken : default);
            }
            return count;
        }

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[bufferSize];
            while (await ReadAsync(buffer, cancellationToken) is int count and not 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
        }

        protected override void Dispose(bool disposing) => IsDisposed = true;
    }
}
