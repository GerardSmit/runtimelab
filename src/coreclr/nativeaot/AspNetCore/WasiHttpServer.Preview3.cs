// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The server on WASI preview 3 (WasiVersion=p3): "wasi:http/handler" is an async export, so an instance handles many
// requests at the same time. The bodies are streams of the component model, which WasiAsync makes a Stream of, and the
// trailers after them are futures, which tell whether a body is complete. The structures in memory follow the canonical
// ABI, for the types in WasiPreview3Http.wit of the compiler package.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using NativeAot.AspNetCore;

namespace Wasi.AspNetCore
{
    internal sealed partial class WasiHttpServer
    {
        // handle: async func(request: request) -> result<response, error-code>
        [UnmanagedCallersOnly(EntryPoint = "[async-lift]wasi:http/handler@0.3.0#handle")]
        private static int HandlePreview3(int request)
        {
            // ILC compiles the exports for both versions, and the linker leaves out the one that the world does not have.
            if (!IsPreview3)
            {
                return 0;
            }
            return WasiAsync.Export(
                cancellationToken => HandlePreview3Async(request, cancellationToken),
                static response => WasiHttpPreview3Request.Imports.ReturnHandle(0, response.Handle, 0, 0, 0, 0, 0, 0),
                static response => response.CompleteAsync());
        }

        [UnmanagedCallersOnly(EntryPoint = "[callback][async-lift]wasi:http/handler@0.3.0#handle")]
        private static int HandlePreview3Callback(int code, int waitable, int payload)
        {
            if (!IsPreview3)
            {
                return 0;
            }
            return WasiAsync.ExportCallback(code, waitable, payload);
        }

        // Completes when the response starts. The export then returns it, and goes on until the request is done.
        private static async Task<WasiHttpPreview3Response> HandlePreview3Async(int request, CancellationToken cancellationToken)
        {
            await EnsureApplicationStartedAsync();

            WasiHttpServer? server = s_current;
            if (server is null)
            {
                // The application has stopped its host.
                WasiHttpPreview3Request.Imports.RequestDrop(request);
                return WasiHttpPreview3Response.CreateEmpty(StatusCodes.Status503ServiceUnavailable);
            }

            WasiHttpPreview3Request hostRequest;
            try
            {
                hostRequest = WasiHttpPreview3Request.Create(request);
            }
            catch (UriFormatException)
            {
                WasiHttpPreview3Request.Imports.RequestDrop(request);
                return WasiHttpPreview3Response.CreateEmpty(StatusCodes.Status400BadRequest);
            }
            return await hostRequest.RunAsync(server._process!, cancellationToken);
        }
    }

    /// <summary>A response for the host, with the work that is left once the host has it.</summary>
    internal sealed class WasiHttpPreview3Response
    {
        private readonly Task _remaining;
        private readonly Action? _onReturned;

        public WasiHttpPreview3Response(int handle, Task remaining, Action? onReturned = null)
        {
            Handle = handle;
            _remaining = remaining;
            _onReturned = onReturned;
        }

        public int Handle { get; }

        public static WasiHttpPreview3Response CreateEmpty(int statusCode)
        {
            int response = WasiHttpPreview3Request.CreateResponse(WasiHttpPreview3Request.Imports.FieldsNew(), statusCode, 0, false, out int trailers);
            return new WasiHttpPreview3Response(response, WasiHttpPreview3Request.CompleteTrailersAsync(trailers, isError: false));
        }

        public Task CompleteAsync()
        {
            _onReturned?.Invoke();
            return _remaining;
        }
    }

    internal sealed unsafe class WasiHttpPreview3Request : HostRequest
    {
        // result<option<trailers>, error-code> and result<_, error-code>: the discriminant, and at offset 8 the value or
        // the error-code, whose first byte is its case.
        private const int ResultSize = 40;
        private const int ResultValueOffset = 8;
        private const byte InternalError = 38;
        private const int HeaderErrorForbidden = 1;
        private const int HeaderErrorOther = 4;

        private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _isHead;
        private readonly RequestStream _requestBody;
        private Stream? _output;
        private int _trailers;
        private Task _trailersTask = Task.CompletedTask;
        // What the application wrote synchronously before the host had the response, and with that a reader of the body.
        private MemoryStream? _pending;
        private bool _returned;

        private WasiHttpPreview3Request(string method, Uri uri, HeaderDictionary headers, RequestStream body, bool canHaveBody)
            : base(method, uri, headers, canHaveBody ? body : null)
        {
            _isHead = HttpMethods.IsHead(method);
            _requestBody = body;
            body.Request = this;
        }

        public static WasiHttpPreview3Request Create(int request)
        {
            HeaderDictionary headers = new();
            foreach ((string name, string value) in TakeFields(Imports.RequestGetHeaders(request)))
            {
                headers.Append(name, value);
            }

            // method: the case, and the string of the last one
            int* result = stackalloc int[4];
            Imports.RequestGetMethod(request, result);
            string method = *(byte*)result switch
            {
                0 => HttpMethods.Get,
                1 => HttpMethods.Head,
                2 => HttpMethods.Post,
                3 => HttpMethods.Put,
                4 => HttpMethods.Delete,
                5 => HttpMethods.Connect,
                6 => HttpMethods.Options,
                7 => HttpMethods.Trace,
                8 => HttpMethods.Patch,
                _ => TakeString(result[1], result[2]),
            };

            // option<scheme>
            Imports.RequestGetScheme(request, result);
            string? scheme = *(byte*)result == 0 ? null : *(byte*)(result + 1) switch
            {
                0 => "http",
                1 => "https",
                _ => TakeString(result[2], result[3]),
            };

            // option<string>
            Imports.RequestGetAuthority(request, result);
            string? authority = *(byte*)result == 0 ? null : TakeString(result[1], result[2]);
            Imports.RequestGetPathWithQuery(request, result);
            string? path = *(byte*)result == 0 ? null : TakeString(result[1], result[2]);

            Uri uri = WasiHttpServer.CreateUri(scheme, authority, path, headers);
            return new WasiHttpPreview3Request(method, uri, headers, new RequestStream(request), WasiHttpServer.CanHaveBody(method, headers));
        }

        // Runs the application, and returns the response when it starts.
        public async Task<WasiHttpPreview3Response> RunAsync(Func<HostRequest, Task> process, CancellationToken cancellationToken)
        {
            // The host cancels the call when the client goes away before the response.
            CancellationTokenRegistration registration = cancellationToken.Register(static request => ((WasiHttpPreview3Request)request!).Abort(), this);
            Task processing = ProcessAsync();
            if (await Task.WhenAny(_started.Task, processing) == processing)
            {
                // The response has started by now, unless the server failed.
                await processing;
            }
            return new WasiHttpPreview3Response(await _started.Task, processing, () => _returned = true);

            async Task ProcessAsync()
            {
                try
                {
                    await process(this);
                }
                finally
                {
                    registration.Dispose();
                    await _requestBody.CloseAsync();
                }
            }
        }

        protected override void OnStarted()
        {
            int fields = Imports.FieldsNew();
            foreach (KeyValuePair<string, StringValues> header in Headers)
            {
                foreach (string? value in header.Value)
                {
                    // Not a header of the connection (Connection, Transfer-Encoding), which is the host's.
                    if (!TryAppend(fields, header.Key, value ?? "", out int error) && error != HeaderErrorForbidden)
                    {
                        Imports.FieldsDrop(fields);
                        throw new InvalidOperationException($"The host does not accept the response header '{header.Key}'.");
                    }
                }
            }

            // A response that never has a body can still tell the length of one, which the host would check.
            bool hasBody = !_isHead && StatusCode is not (StatusCodes.Status204NoContent or StatusCodes.Status304NotModified);
            long body = hasBody ? Imports.BodyNew() : 0;
            int response = CreateResponse(fields, StatusCode, (int)body, hasBody, out _trailers);
            if (hasBody)
            {
                _output = WasiAsync.OpenWrite((int)(body >> 32), Imports.BodyWrite, Imports.BodyCancelWrite, Imports.BodyDropWritable);
            }
            if (response == 0)
            {
                _output?.Dispose();
                _output = null;
                CompleteTrailers(isError: true);
                throw new InvalidOperationException($"The host does not accept the status code {StatusCode}.");
            }
            _started.TrySetResult(response);
        }

        // Returns 0 when the host does not accept the status code. The caller completes the trailers in any case.
        internal static int CreateResponse(int fields, int statusCode, int body, bool hasBody, out int trailers)
        {
            long trailersEnds = Imports.TrailersNew();
            trailers = (int)(trailersEnds >> 32);
            int* result = stackalloc int[2];
            Imports.ResponseNew(fields, hasBody ? 1 : 0, body, (int)trailersEnds, result);
            // How sending the response ended. A client that goes away also ends the body.
            Imports.SentDropReadable(result[1]);
            if ((uint)statusCode > ushort.MaxValue || Imports.ResponseSetStatusCode(result[0], statusCode) != 0)
            {
                Imports.ResponseDrop(result[0]);
                return 0;
            }
            return result[0];
        }

        protected override async ValueTask WriteBodyAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            await WritePendingAsync(cancellationToken);
            await WriteOutputAsync(data, cancellationToken);
        }

        private async ValueTask WritePendingAsync(CancellationToken cancellationToken)
        {
            if (_pending is { } pending)
            {
                _pending = null;
                await WriteOutputAsync(pending.GetBuffer().AsMemory(0, (int)pending.Length), cancellationToken);
            }
        }

        private async ValueTask WriteOutputAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            // Like Kestrel, a write to a client that went away does nothing.
            if (_output is null)
            {
                return;
            }
            try
            {
                await _output.WriteAsync(data, cancellationToken);
            }
            catch (IOException)
            {
                Abort();
            }
            catch (ObjectDisposedException) when (_output is null)
            {
                // The application aborted the request during the write.
            }
        }

        protected override void WriteBody(ReadOnlySpan<byte> data)
        {
            if (!_returned || _pending is not null)
            {
                // Nothing reads the body before the export returned the response, so a write would block for ever.
                (_pending ??= new MemoryStream()).Write(data);
                return;
            }
            WriteOutputAsync(data.ToArray(), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }

        protected override async ValueTask EndBodyAsync(Exception? error)
        {
            if (error is null)
            {
                await WritePendingAsync(CancellationToken.None);
            }
            // The host aborts the response when its body ends with an error.
            bool isError = error is not null || RequestAborted.IsCancellationRequested;
            _output?.Dispose();
            _output = null;
            CompleteTrailers(isError);
            await _trailersTask;
        }

        public override void Abort()
        {
            _output?.Dispose();
            _output = null;
            CompleteTrailers(isError: true);
            base.Abort();
        }

        private void CompleteTrailers(bool isError)
        {
            if (_trailers != 0)
            {
                int trailers = _trailers;
                _trailers = 0;
                _trailersTask = CompleteTrailersAsync(trailers, isError);
            }
        }

        // result<option<trailers>, error-code>: ok, without trailers, or an error.
        internal static Task CompleteTrailersAsync(int trailers, bool isError)
            => WasiAsync.WriteFuture(trailers, ResultSize, isError ? LowerError : LowerOk, Imports.TrailersWrite, Imports.TrailersCancelWrite, Imports.TrailersDropWritable);

        private static void LowerOk(nint memory) => new Span<byte>((void*)memory, ResultSize).Clear();

        private static void LowerError(nint memory)
        {
            LowerOk(memory);
            Marshal.WriteByte(memory, 1);
            Marshal.WriteByte(memory, ResultValueOffset, InternalError);
        }

        private static bool TryAppend(int fields, string name, string value, out int error)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            byte[] valueBytes = Encoding.UTF8.GetBytes(value);
            // result<_, header-error>
            int* result = stackalloc int[5];
            fixed (byte* pName = nameBytes, pValue = valueBytes)
            {
                Imports.FieldsAppend(fields, pName, nameBytes.Length, pValue, valueBytes.Length, result);
            }
            error = 0;
            if (*(byte*)result == 0)
            {
                return true;
            }
            error = *(byte*)(result + 1);
            if (error == HeaderErrorOther && *(byte*)(result + 2) != 0)
            {
                TakeString(result[3], result[4]);
            }
            return false;
        }

        // Returns the entries of the fields, and drops them.
        private static List<(string Name, string Value)> TakeFields(int fields)
        {
            int* list = stackalloc int[2];
            Imports.FieldsCopyAll(fields, list);
            Imports.FieldsDrop(fields);

            List<(string, string)> entries = new(list[1]);
            int* entry = (int*)list[0];
            for (int i = 0; i < list[1]; i++, entry += 4)
            {
                entries.Add((TakeString(entry[0], entry[1]), TakeString(entry[2], entry[3])));
            }
            if (list[1] != 0)
            {
                NativeMemory.Free((void*)list[0]);
            }
            return entries;
        }

        // The host allocated the memory with "cabi_realloc", which is realloc of the C library.
        private static string TakeString(int data, int length)
        {
            if (length == 0)
            {
                return "";
            }
            string value = Encoding.UTF8.GetString((byte*)data, length);
            NativeMemory.Free((void*)data);
            return value;
        }

        // The body of the request, read from the host as the application reads it. It owns the request.
        private sealed class RequestStream : Stream
        {
            private int _request;
            private Stream? _input;
            private int _trailers;
            private int _consumed;
            private bool _ended;

            public RequestStream(int request) => _request = request;

            public WasiHttpPreview3Request Request { get; set; } = null!;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_ended || buffer.IsEmpty)
                {
                    return 0;
                }
                if (_input is null)
                {
                    Open();
                }
                int count = await _input!.ReadAsync(buffer, cancellationToken);
                if (count == 0 && _trailers != 0)
                {
                    // Only the trailers tell whether the body is complete.
                    _ended = true;
                    int trailers = _trailers;
                    _trailers = 0;
                    bool isError = await WasiAsync.ReadFuture(trailers, ResultSize, ReadTrailers,
                        Imports.RequestTrailersRead, Imports.RequestTrailersCancelRead, Imports.RequestTrailersDropReadable, cancellationToken);
                    if (isError)
                    {
                        Request.Abort();
                        throw new IOException("The client closed the connection before the end of the request body.");
                    }
                }
                return count;
            }

            private void Open()
            {
                // The component tells the host how it dealt with the body, once it did.
                long consumed = Imports.ConsumedNew();
                _consumed = (int)(consumed >> 32);
                int* result = stackalloc int[2];
                Imports.RequestConsumeBody(_request, (int)consumed, result);
                _request = 0;
                _input = WasiAsync.OpenRead(result[0], Imports.RequestBodyRead, Imports.RequestBodyCancelRead, Imports.RequestBodyDropReadable);
                _trailers = result[1];
            }

            // Whether the body ended with an error. ASP.NET Core gets no trailers.
            private static bool ReadTrailers(nint memory)
            {
                bool isError = Marshal.ReadByte(memory) != 0;
                if (!isError && Marshal.ReadByte(memory, ResultValueOffset) != 0)
                {
                    Imports.FieldsDrop(Marshal.ReadInt32(memory, ResultValueOffset + 4));
                }
                return isError;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (!Request.AllowSynchronousIO)
                {
                    throw new InvalidOperationException("Synchronous operations are disallowed. Call ReadAsync or set AllowSynchronousIO to true instead.");
                }
                return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
            }

            // Drops what the application did not read, once the request is done.
            public async Task CloseAsync()
            {
                _ended = true;
                if (_request != 0)
                {
                    Imports.RequestDrop(_request);
                    _request = 0;
                }
                _input?.Dispose();
                if (_trailers != 0)
                {
                    Imports.RequestTrailersDropReadable(_trailers);
                    _trailers = 0;
                }
                if (_consumed != 0)
                {
                    int consumed = _consumed;
                    _consumed = 0;
                    await WasiAsync.WriteFuture(consumed, ResultSize, LowerOk, Imports.ConsumedWrite, Imports.ConsumedCancelWrite, Imports.ConsumedDropWritable);
                }
            }

            public override void Flush() { }
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

#pragma warning disable SYSLIB1054 // LibraryImport does not pass WasmImportLinkage on to the import that it generates.
        internal static class Imports
        {
            private const string Types = "wasi:http/types@0.3.0";
            private const string ResponseNewName = "[static]response.new";
            private const string ConsumeBodyName = "[static]request.consume-body";

            [DllImport("[export]wasi:http/handler@0.3.0", EntryPoint = "[task-return]handle"), WasmImportLinkage]
            internal static extern void ReturnHandle(int isError, int response, int p2, long p3, int p4, int p5, int p6, int p7);

            [DllImport(Types, EntryPoint = "[constructor]fields"), WasmImportLinkage]
            internal static extern int FieldsNew();
            [DllImport(Types, EntryPoint = "[method]fields.append"), WasmImportLinkage]
            internal static extern void FieldsAppend(int fields, byte* name, int nameLength, byte* value, int valueLength, int* result);
            [DllImport(Types, EntryPoint = "[method]fields.copy-all"), WasmImportLinkage]
            internal static extern void FieldsCopyAll(int fields, int* result);
            [DllImport(Types, EntryPoint = "[resource-drop]fields"), WasmImportLinkage]
            internal static extern void FieldsDrop(int fields);

            [DllImport(Types, EntryPoint = "[method]request.get-method"), WasmImportLinkage]
            internal static extern void RequestGetMethod(int request, int* result);
            [DllImport(Types, EntryPoint = "[method]request.get-scheme"), WasmImportLinkage]
            internal static extern void RequestGetScheme(int request, int* result);
            [DllImport(Types, EntryPoint = "[method]request.get-authority"), WasmImportLinkage]
            internal static extern void RequestGetAuthority(int request, int* result);
            [DllImport(Types, EntryPoint = "[method]request.get-path-with-query"), WasmImportLinkage]
            internal static extern void RequestGetPathWithQuery(int request, int* result);
            [DllImport(Types, EntryPoint = "[method]request.get-headers"), WasmImportLinkage]
            internal static extern int RequestGetHeaders(int request);
            [DllImport(Types, EntryPoint = "[resource-drop]request"), WasmImportLinkage]
            internal static extern void RequestDrop(int request);
            [DllImport(Types, EntryPoint = ConsumeBodyName), WasmImportLinkage]
            internal static extern void RequestConsumeBody(int request, int consumed, int* result);

            // How the component dealt with the body: future<result<_, error-code>>
            [DllImport(Types, EntryPoint = "[future-new-0]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern long ConsumedNew();
            [DllImport(Types, EntryPoint = "[async-lower][future-write-0]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int ConsumedWrite(int future, nint buffer);
            [DllImport(Types, EntryPoint = "[future-cancel-write-0]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int ConsumedCancelWrite(int future);
            [DllImport(Types, EntryPoint = "[future-drop-writable-0]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern void ConsumedDropWritable(int future);

            // The body of the request: stream<u8>
            [DllImport(Types, EntryPoint = "[async-lower][stream-read-1]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int RequestBodyRead(int stream, nint buffer, int count);
            [DllImport(Types, EntryPoint = "[stream-cancel-read-1]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int RequestBodyCancelRead(int stream);
            [DllImport(Types, EntryPoint = "[stream-drop-readable-1]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern void RequestBodyDropReadable(int stream);

            // Its trailers: future<result<option<trailers>, error-code>>
            [DllImport(Types, EntryPoint = "[async-lower][future-read-2]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int RequestTrailersRead(int future, nint buffer);
            [DllImport(Types, EntryPoint = "[future-cancel-read-2]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int RequestTrailersCancelRead(int future);
            [DllImport(Types, EntryPoint = "[future-drop-readable-2]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern void RequestTrailersDropReadable(int future);

            [DllImport(Types, EntryPoint = ResponseNewName), WasmImportLinkage]
            internal static extern void ResponseNew(int headers, int hasContents, int contents, int trailers, int* result);
            [DllImport(Types, EntryPoint = "[method]response.set-status-code"), WasmImportLinkage]
            internal static extern int ResponseSetStatusCode(int response, int statusCode);
            [DllImport(Types, EntryPoint = "[resource-drop]response"), WasmImportLinkage]
            internal static extern void ResponseDrop(int response);

            // The body of the response: stream<u8>
            [DllImport(Types, EntryPoint = "[stream-new-0]" + ResponseNewName), WasmImportLinkage]
            internal static extern long BodyNew();
            [DllImport(Types, EntryPoint = "[async-lower][stream-write-0]" + ResponseNewName), WasmImportLinkage]
            internal static extern int BodyWrite(int stream, nint buffer, int count);
            [DllImport(Types, EntryPoint = "[stream-cancel-write-0]" + ResponseNewName), WasmImportLinkage]
            internal static extern int BodyCancelWrite(int stream);
            [DllImport(Types, EntryPoint = "[stream-drop-writable-0]" + ResponseNewName), WasmImportLinkage]
            internal static extern void BodyDropWritable(int stream);

            // Its trailers: future<result<option<trailers>, error-code>>
            [DllImport(Types, EntryPoint = "[future-new-1]" + ResponseNewName), WasmImportLinkage]
            internal static extern long TrailersNew();
            [DllImport(Types, EntryPoint = "[async-lower][future-write-1]" + ResponseNewName), WasmImportLinkage]
            internal static extern int TrailersWrite(int future, nint buffer);
            [DllImport(Types, EntryPoint = "[future-cancel-write-1]" + ResponseNewName), WasmImportLinkage]
            internal static extern int TrailersCancelWrite(int future);
            [DllImport(Types, EntryPoint = "[future-drop-writable-1]" + ResponseNewName), WasmImportLinkage]
            internal static extern void TrailersDropWritable(int future);

            // How sending the response ended: future<result<_, error-code>>
            [DllImport(Types, EntryPoint = "[future-drop-readable-2]" + ResponseNewName), WasmImportLinkage]
            internal static extern void SentDropReadable(int future);
        }
#pragma warning restore SYSLIB1054
    }
}
