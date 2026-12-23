// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Runtime.InteropServices.Wasi;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Test.WasiP3Exports;
using Wasi.Clocks;
using Wasi.Http;

// A component for WASI preview 3 that exports async functions (see world.wit), which test-packages.ps1 calls through
// "wasmtime run --invoke" and "wasmtime serve".
[WitExport]
internal class Exports : IExports
{
    public static async Task<uint> AddLaterAsync(uint a, uint b, CancellationToken cancellationToken)
    {
        await Task.Delay(20, cancellationToken);
        await MonotonicClock.WaitForAsync(20_000_000, cancellationToken);
        return a + b;
    }

    public static Task<uint> WaitInAsyncExportAsync(CancellationToken cancellationToken) => Task.FromResult(AddLaterAsync(40, 2, default).Result);

    // Whether a blocking wait throws, since a synchronous export can't wait.
    public static bool WaitInSyncExport()
    {
        try
        {
            Task.Delay(1).Wait();
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return true;
        }
    }
}

[WitExport]
internal class Handler : IHandler
{
    public static async Task<Types.Response> HandleAsync(Types.Request request, CancellationToken cancellationToken)
    {
        string? path = request.GetPathWithQuery();
        request.Dispose();
        return CreateResponse(path == "/together" ? await EndTogetherAsync() : await GetTextAsync(path == "/meet", cancellationToken));
    }

    // Three calls, of which the first two end with the same event, and without anything left to do. The third one goes on
    // waiting, and has to get its events although the call that waited for them all is gone, and the next one too.
    private static readonly TaskCompletionSource s_allArrived = new();
    private static Task? s_sharedWait;
    private static int s_togetherRequests;

    private static async Task<string> EndTogetherAsync()
    {
        if (++s_togetherRequests == 3)
        {
            s_sharedWait = MonotonicClock.WaitForAsync(50_000_000);
            Task longerWait = MonotonicClock.WaitForAsync(300_000_000);
            s_allArrived.SetResult();
            await longerWait;
            return "Third request";
        }

        await s_allArrived.Task;
        await s_sharedWait!;
        throw new WitException<Types.ErrorCode>(Types.ErrorCode.ConfigurationError);
    }

    private static readonly TaskCompletionSource s_bothArrived = new();
    private static int s_requests;

    // Two requests to "/meet" wait for each other, so they only complete when both run in this instance at the same time.
    // Others don't wait: the host decides when it starts a new instance, whose first request can also be its last one.
    private static async Task<string> GetTextAsync(bool meet, CancellationToken cancellationToken)
    {
        int number = ++s_requests;
        if (meet && number == 2)
        {
            s_bothArrived.SetResult();
        }

        try
        {
            if (meet)
            {
                await s_bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            // A blocking wait of one request while others wait for events.
            if (number % 2 == 1)
            {
                Task.Delay(30).Wait();
            }
            await Task.Delay(number % 2 == 1 ? 10 : 50, cancellationToken);
            // Drops the handles that the requests before this one left behind. Not in each request, since they also have to
            // work when that is late.
            if (number % 3 == 0)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            return $"Request {number} of {s_requests}";
        }
        catch (TimeoutException)
        {
            return $"Request {number} was alone";
        }
    }

    private static Types.Response CreateResponse(string text)
    {
        // The host reads the body after the export returned the response. Nothing looks at how sending it ended.
        (Types.Response response, _) = Types.Response.New(new Types.Fields(), new Body(text), Task.FromResult<Types.Fields?>(null));
        return response;
    }

    // Three parts, with time between them.
    private sealed class Body(string text) : Stream
    {
        private int _part;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_part == 3)
            {
                return 0;
            }
            await Task.Delay(5, cancellationToken);
            return Encoding.UTF8.GetBytes($"{text}, part {_part++}\n", buffer.Span);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
