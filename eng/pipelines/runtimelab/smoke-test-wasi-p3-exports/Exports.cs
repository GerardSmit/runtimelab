// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// A component for WASI preview 3 that exports async functions (see world.wit), which test-packages.ps1 calls through
// "wasmtime run --invoke" and "wasmtime serve".
internal static class Exports
{
    [DllImport("wasi:clocks/monotonic-clock@0.3.0", EntryPoint = "[async-lower]wait-for"), WasmImportLinkage]
    private static extern int WaitFor(ulong nanoseconds);

    // add-later: async func(a: u32, b: u32) -> u32
    [UnmanagedCallersOnly(EntryPoint = "[async-lift]add-later")]
    private static int AddLater(uint a, uint b) => WasiAsync.Export(cancellationToken => AddLaterAsync(a, b, cancellationToken), ReturnAddLater);

    [UnmanagedCallersOnly(EntryPoint = "[callback][async-lift]add-later")]
    private static int AddLaterCallback(int code, int waitable, int payload) => WasiAsync.ExportCallback(code, waitable, payload);

    [DllImport("[export]$root", EntryPoint = "[task-return]add-later"), WasmImportLinkage]
    private static extern void ReturnAddLater(uint result);

    private static async Task<uint> AddLaterAsync(uint a, uint b, CancellationToken cancellationToken)
    {
        await Task.Delay(20, cancellationToken);
        await WasiAsync.FromSubtask(WaitFor(20_000_000), cancellationToken);
        return a + b;
    }

    // wait-in-async-export: async func() -> u32
    [UnmanagedCallersOnly(EntryPoint = "[async-lift]wait-in-async-export")]
    private static int WaitInAsyncExport() => WasiAsync.Export(_ => Task.FromResult(AddLaterAsync(40, 2, default).Result), ReturnWaitInAsyncExport);

    [UnmanagedCallersOnly(EntryPoint = "[callback][async-lift]wait-in-async-export")]
    private static int WaitInAsyncExportCallback(int code, int waitable, int payload) => WasiAsync.ExportCallback(code, waitable, payload);

    [DllImport("[export]$root", EntryPoint = "[task-return]wait-in-async-export"), WasmImportLinkage]
    private static extern void ReturnWaitInAsyncExport(uint result);

    // wait-in-sync-export: func() -> bool. Whether a blocking wait throws, since a synchronous export can't wait.
    [UnmanagedCallersOnly(EntryPoint = "wait-in-sync-export")]
    private static int WaitInSyncExport()
    {
        try
        {
            Task.Delay(1).Wait();
            return 0;
        }
        catch (PlatformNotSupportedException)
        {
            return 1;
        }
    }

    // wasi:http/handler: handle: async func(request: request) -> result<response, error-code>
    [UnmanagedCallersOnly(EntryPoint = "[async-lift]wasi:http/handler@0.3.0#handle")]
    private static int Handle(int request)
    {
        string path = Http.GetPath(request);
        Http.DropRequest(request);
        if (path == "/together")
        {
            // An error-code without a response, "configuration-error", when there is none.
            return WasiAsync.Export(EndTogetherAsync,
                static response => Http.ReturnHandle(response is null ? 1 : 0, response?.Handle ?? 37, 0, 0, 0, 0, 0, 0),
                static response => response?.WriteBodyAsync() ?? Task.CompletedTask);
        }

        return WasiAsync.Export(HandleAsync, static response => Http.ReturnHandle(0, response.Handle, 0, 0, 0, 0, 0, 0), static response => response.WriteBodyAsync());
    }

    [UnmanagedCallersOnly(EntryPoint = "[callback][async-lift]wasi:http/handler@0.3.0#handle")]
    private static int HandleCallback(int code, int waitable, int payload) => WasiAsync.ExportCallback(code, waitable, payload);

    // Three calls, of which the first two end with the same event, and without anything left to do. The third one goes on
    // waiting, and has to get its events although the call that waited for them all is gone, and the next one too.
    private static readonly TaskCompletionSource s_allArrived = new();
    private static Task? s_sharedWait;
    private static int s_togetherRequests;

    private static async Task<Response?> EndTogetherAsync(CancellationToken cancellationToken)
    {
        if (++s_togetherRequests == 3)
        {
            s_sharedWait = WasiAsync.FromSubtask(WaitFor(50_000_000));
            Task longerWait = WasiAsync.FromSubtask(WaitFor(300_000_000));
            s_allArrived.SetResult();
            await longerWait;
            return new Response("Third request");
        }

        await s_allArrived.Task;
        await s_sharedWait!;
        return null;
    }

    private static readonly TaskCompletionSource s_bothArrived = new();
    private static int s_requests;

    // The first two requests wait for each other, so they only complete when both run in this instance at the same time.
    private static async Task<Response> HandleAsync(CancellationToken cancellationToken)
    {
        int number = ++s_requests;
        if (number == 2)
        {
            s_bothArrived.SetResult();
        }

        string text;
        try
        {
            await s_bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            // A blocking wait of one request while others wait for events.
            if (number % 2 == 1)
            {
                Task.Delay(30).Wait();
            }
            await Task.Delay(number % 2 == 1 ? 10 : 50, cancellationToken);
            text = $"Request {number} of {s_requests}";
        }
        catch (TimeoutException)
        {
            text = $"Request {number} was alone";
        }
        return new Response(text);
    }

    private sealed class Response
    {
        private readonly string _text;
        private readonly Stream _body;
        private readonly int _trailers;

        internal unsafe Response(string text)
        {
            _text = text;
            long body = Http.NewBody();
            long trailers = Http.NewTrailers();
            _body = WasiAsync.OpenWrite((int)(body >> 32), Http.WriteBody, Http.CancelWriteBody, Http.DropBody);
            _trailers = (int)(trailers >> 32);

            int* result = stackalloc int[2];
            Http.NewResponse(Http.NewFields(), 1, (int)body, (int)trailers, (nint)result);
            Handle = result[0];
            // Nothing looks at how sending the response ended.
            Http.DropSent(result[1]);
        }

        internal int Handle { get; }

        // Runs after the export returned the response, whose body the host then reads.
        internal async Task WriteBodyAsync()
        {
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    await _body.WriteAsync(Encoding.UTF8.GetBytes($"{_text}, part {i}\n"));
                    await Task.Delay(5);
                }
            }
            catch (IOException)
            {
                // The client is gone.
            }
            _body.Dispose();

            // result<option<trailers>, error-code>: ok, without trailers.
            await WasiAsync.WriteFuture(_trailers, 40, static memory =>
            {
                for (int i = 0; i < 40; i++)
                {
                    Marshal.WriteByte(memory, i, 0);
                }
            }, Http.WriteTrailers, Http.CancelWriteTrailers, Http.DropTrailers);
        }
    }

    private static class Http
    {
        private const string Types = "wasi:http/types@0.3.0";
        private const string New = "[static]response.new";

        [DllImport("[export]wasi:http/handler@0.3.0", EntryPoint = "[task-return]handle"), WasmImportLinkage]
        internal static extern void ReturnHandle(int isError, int response, int p2, long p3, int p4, int p5, int p6, int p7);

        [DllImport(Types, EntryPoint = "[resource-drop]request"), WasmImportLinkage]
        internal static extern void DropRequest(int request);
        [DllImport(Types, EntryPoint = "[method]request.get-path-with-query"), WasmImportLinkage]
        private static extern unsafe void RequestGetPathWithQuery(int request, nint result);

        internal static unsafe string GetPath(int request)
        {
            // option<string>
            int* result = stackalloc int[3];
            RequestGetPathWithQuery(request, (nint)result);
            if (*(byte*)result == 0 || result[2] == 0)
            {
                return "";
            }
            string path = Marshal.PtrToStringUTF8(result[1], result[2]);
            NativeMemory.Free((void*)result[1]);
            return path;
        }

        [DllImport(Types, EntryPoint = "[constructor]fields"), WasmImportLinkage]
        internal static extern int NewFields();
        [DllImport(Types, EntryPoint = New), WasmImportLinkage]
        internal static extern void NewResponse(int headers, int hasContents, int contents, int trailers, nint result);

        [DllImport(Types, EntryPoint = "[stream-new-0]" + New), WasmImportLinkage]
        internal static extern long NewBody();
        [DllImport(Types, EntryPoint = "[async-lower][stream-write-0]" + New), WasmImportLinkage]
        internal static extern int WriteBody(int stream, nint buffer, int count);
        [DllImport(Types, EntryPoint = "[stream-cancel-write-0]" + New), WasmImportLinkage]
        internal static extern int CancelWriteBody(int stream);
        [DllImport(Types, EntryPoint = "[stream-drop-writable-0]" + New), WasmImportLinkage]
        internal static extern void DropBody(int stream);

        [DllImport(Types, EntryPoint = "[future-new-1]" + New), WasmImportLinkage]
        internal static extern long NewTrailers();
        [DllImport(Types, EntryPoint = "[async-lower][future-write-1]" + New), WasmImportLinkage]
        internal static extern int WriteTrailers(int future, nint buffer);
        [DllImport(Types, EntryPoint = "[future-cancel-write-1]" + New), WasmImportLinkage]
        internal static extern int CancelWriteTrailers(int future);
        [DllImport(Types, EntryPoint = "[future-drop-writable-1]" + New), WasmImportLinkage]
        internal static extern void DropTrailers(int future);

        [DllImport(Types, EntryPoint = "[future-drop-readable-2]" + New), WasmImportLinkage]
        internal static extern void DropSent(int future);
    }
}
