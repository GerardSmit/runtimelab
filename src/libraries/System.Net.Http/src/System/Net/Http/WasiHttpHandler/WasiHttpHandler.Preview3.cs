// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace System.Net.Http
{
    // NAOT-LLVM: HttpClient on wasi:http of WASI preview 3 (WasiVersion=p3), instead of the preview 2 interfaces of
    // WasiHttpHandler.cs: "client.send" is an async function, the bodies are streams, and the trailers are futures.
    // The structures in memory follow the canonical ABI, for the types in WasiPreview3Http.wit of the build integration.
    internal static unsafe class WasiHttpPreview3
    {
        // The switch of the event loop in CoreLib, which the build integration always passes.
        [FeatureSwitchDefinition("System.Threading.WasiAsyncEventLoop.IsSupported")]
        internal static bool IsSupported => AppContext.TryGetSwitch("System.Threading.WasiAsyncEventLoop.IsSupported", out bool isSupported) && isSupported;

        // result<_, error-code>, result<option<trailers>, error-code> and result<response, error-code> have the same
        // layout: the discriminant, and at offset 8 the value or the error-code, whose first byte is its case.
        private const int ResultSize = 40;
        private const int ResultValueOffset = 8;

        private const int OptionPayloadOffset = 4;

        internal static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri? uri = request.RequestUri;
            if (uri is null)
            {
                throw new ArgumentException(null, nameof(request));
            }
            cancellationToken.ThrowIfCancellationRequested();

            // The length of a buffered content becomes a header only when something asks for it.
            _ = request.Content?.Headers.ContentLength;

            int requestHandle = CreateRequest(request, uri, out Stream? bodyStream, out int trailers);
            var body = new RequestBody(request.Content, bodyStream, trailers, cancellationToken);
            nint result = Marshal.AllocHGlobal(ResultSize);
            try
            {
                // The call has to be there before the body, which waits for a reader.
                Task send = WasiAsync.FromSubtask(Imports.Send(requestHandle, result), body.SendToken);
                body.Start();
                try
                {
                    await send.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    body.ThrowIfContentFailed();
                    cancellationToken.ThrowIfCancellationRequested();
                    throw;
                }

                if (Marshal.ReadByte(result) != 0)
                {
                    body.ThrowIfContentFailed();
                    throw CreateException(Marshal.ReadByte(result, ResultValueOffset));
                }
                return CreateResponse(request, Marshal.ReadInt32(result, ResultValueOffset), body);
            }
            catch
            {
                body.Cancel();
                throw;
            }
            finally
            {
                body.Release();
                Marshal.FreeHGlobal(result);
            }
        }

        private static int CreateRequest(HttpRequestMessage message, Uri uri, out Stream? body, out int trailers)
        {
            int headers = CreateHeaders(message);

            int contents = 0;
            body = null;
            if (message.Content is not null)
            {
                long ends = Imports.RequestBodyNew();
                contents = (int)ends;
                body = WasiAsync.OpenWrite((int)(ends >> 32), Imports.RequestBodyWrite, Imports.RequestBodyCancelWrite, Imports.RequestBodyDropWritable);
            }

            long trailersEnds = Imports.RequestTrailersNew();
            trailers = (int)(trailersEnds >> 32);

            int* result = stackalloc int[2];
            Imports.RequestNew(headers, message.Content is not null ? 1 : 0, contents, (int)trailersEnds, 0, 0, result);
            int request = result[0];
            // How sending the request ended. A failure is the result of the call too.
            Imports.RequestSentDropReadable(result[1]);

            string? otherMethod = null;
            int method = message.Method.Method switch
            {
                "" or "GET" => 0,
                "HEAD" => 1,
                "POST" => 2,
                "PUT" => 3,
                "DELETE" => 4,
                "CONNECT" => 5,
                "OPTIONS" => 6,
                "TRACE" => 7,
                "PATCH" => 8,
                _ => 9,
            };
            if (method == 9)
            {
                otherMethod = message.Method.Method;
            }

            string? otherScheme = null;
            int scheme = uri.Scheme switch
            {
                "http" => 0,
                "https" => 1,
                _ => 2,
            };
            if (scheme == 2)
            {
                otherScheme = uri.Scheme;
            }

            string authority = WasiHttpInterop.ConvertAuthority(uri);
            byte[] methodBytes = Encoding.UTF8.GetBytes(otherMethod ?? "");
            byte[] schemeBytes = Encoding.UTF8.GetBytes(otherScheme ?? "");
            byte[] authorityBytes = Encoding.UTF8.GetBytes(authority);
            byte[] pathBytes = Encoding.UTF8.GetBytes(uri.PathAndQuery);
            fixed (byte* pMethod = methodBytes, pScheme = schemeBytes, pAuthority = authorityBytes, pPath = pathBytes)
            {
                // Each returns a "result" without values.
                if (Imports.RequestSetMethod(request, method, pMethod, methodBytes.Length) != 0 ||
                    Imports.RequestSetScheme(request, 1, scheme, pScheme, schemeBytes.Length) != 0 ||
                    Imports.RequestSetAuthority(request, 1, pAuthority, authorityBytes.Length) != 0 ||
                    Imports.RequestSetPathWithQuery(request, 1, pPath, pathBytes.Length) != 0)
                {
                    Imports.RequestDrop(request);
                    body?.Dispose();
                    _ = CompleteAsync(trailers, 0, Imports.RequestTrailersWrite, Imports.RequestTrailersCancelWrite, Imports.RequestTrailersDropWritable);
                    throw new HttpRequestException($"wasi:http does not accept the method, scheme, authority or path of the request to '{uri}'.");
                }
            }
            return request;
        }

        private static int CreateHeaders(HttpRequestMessage message)
        {
            var headers = new List<(byte[] Name, byte[] Value)>();
            AddHeaders(headers, message.Headers);
            if (message.Content is not null)
            {
                AddHeaders(headers, message.Content.Headers);
            }

            // list<tuple<field-name, field-value>>, with the names and the values behind it.
            const int EntrySize = 16;
            int size = headers.Count * EntrySize;
            foreach ((byte[] name, byte[] value) in headers)
            {
                size += name.Length + value.Length;
            }

            byte* buffer = (byte*)NativeMemory.Alloc((nuint)size);
            try
            {
                int* entry = (int*)buffer;
                byte* data = buffer + headers.Count * EntrySize;
                foreach ((byte[] name, byte[] value) in headers)
                {
                    foreach (byte[] bytes in (ReadOnlySpan<byte[]>)[name, value])
                    {
                        bytes.CopyTo(new Span<byte>(data, bytes.Length));
                        *entry++ = (int)data;
                        *entry++ = bytes.Length;
                        data += bytes.Length;
                    }
                }

                // result<fields, header-error>
                int* result = stackalloc int[5];
                Imports.FieldsFromList((int*)buffer, headers.Count, result);
                if (*(byte*)result != 0)
                {
                    string error = *(byte*)(result + 1) switch
                    {
                        0 => "INVALID_SYNTAX",
                        1 => "FORBIDDEN",
                        2 => "IMMUTABLE",
                        3 => "SIZE_EXCEEDED",
                        _ => "OTHER",
                    };
                    throw new HttpRequestException($"Header validation error: {error}");
                }
                return result[1];
            }
            finally
            {
                NativeMemory.Free(buffer);
            }

            static void AddHeaders(List<(byte[] Name, byte[] Value)> list, HttpHeaders source)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in source)
                {
                    byte[] name = Encoding.UTF8.GetBytes(header.Key);
                    foreach (string value in header.Value)
                    {
                        list.Add((name, Encoding.UTF8.GetBytes(value)));
                    }
                }
            }
        }

        private static HttpResponseMessage CreateResponse(HttpRequestMessage request, int response, RequestBody requestBody)
        {
            var message = new HttpResponseMessage((HttpStatusCode)Imports.ResponseGetStatusCode(response)) { RequestMessage = request };
            int headers = Imports.ResponseGetHeaders(response);

            // The caller tells the host how it dealt with the body, once it did.
            long consumedEnds = Imports.ResponseConsumedNew();
            int* result = stackalloc int[2];
            Imports.ResponseConsumeBody(response, (int)consumedEnds, result);

            Stream body = WasiAsync.OpenRead(result[0], Imports.ResponseBodyRead, Imports.ResponseBodyCancelRead, Imports.ResponseBodyDropReadable);
            message.Content = new StreamContent(new ResponseStream(message, body, result[1], (int)(consumedEnds >> 32), requestBody));

            foreach ((string name, string value) in TakeFields(headers))
            {
                if (HeaderDescriptor.TryGet(name, out HeaderDescriptor descriptor) && (descriptor.HeaderType & HttpHeaderType.Content) != 0)
                {
                    message.Content.Headers.TryAddWithoutValidation(name, value);
                }
                else
                {
                    message.Headers.TryAddWithoutValidation(name, value);
                }
            }
            return message;
        }

        // Returns the entries of the fields, and drops them.
        private static List<(string Name, string Value)> TakeFields(int fields)
        {
            var entries = new List<(string, string)>();
            int* list = stackalloc int[2];
            Imports.FieldsCopyAll(fields, list);
            Imports.FieldsDrop(fields);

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

            // The host allocated the memory with "cabi_realloc", which is realloc of the C library.
            static string TakeString(int data, int length)
            {
                if (length == 0)
                {
                    return "";
                }
                string value = Encoding.UTF8.GetString((byte*)data, length);
                NativeMemory.Free((void*)data);
                return value;
            }
        }

        // Completes a future of a result<_, error-code> or result<option<trailers>, error-code>: with ok, without trailers,
        // or with an error.
        private static Task<bool> CompleteAsync(int future, byte isError, Func<int, nint, int> write, Func<int, int> cancelWrite, Action<int> dropWritable) =>
            WasiAsync.WriteFuture(future, ResultSize, memory =>
            {
                new Span<byte>((void*)memory, ResultSize).Clear();
                if (isError != 0)
                {
                    Marshal.WriteByte(memory, isError);
                    Marshal.WriteByte(memory, ResultValueOffset, InternalError);
                }
            }, write, cancelWrite, dropWritable);

        private const byte InternalError = 38;

        private static HttpRequestException CreateException(byte errorCode)
        {
            HttpRequestError error = errorCode switch
            {
                <= 2 => HttpRequestError.NameResolutionError,
                >= 3 and <= 8 => HttpRequestError.ConnectionError,
                >= 12 and <= 14 => HttpRequestError.SecureConnectionError,
                21 or 22 or 23 or 24 or 26 or 27 or 28 or 29 or 30 => HttpRequestError.ConfigurationLimitExceeded,
                25 => HttpRequestError.ResponseEnded,
                31 or 32 or 35 => HttpRequestError.InvalidResponse,
                _ => HttpRequestError.Unknown,
            };
            return new HttpRequestException(error, GetErrorName(errorCode));
        }

        // The cases of error-code, as WasiHttpInterop.ErrorCodeToString names them.
        private static string GetErrorName(byte errorCode)
        {
            ReadOnlySpan<string> names =
            [
                "DNS_TIMEOUT", "DNS_ERROR", "DESTINATION_NOT_FOUND", "DESTINATION_UNAVAILABLE", "DESTINATION_IP_PROHIBITED",
                "DESTINATION_IP_UNROUTABLE", "CONNECTION_REFUSED", "CONNECTION_TERMINATED", "CONNECTION_TIMEOUT",
                "CONNECTION_READ_TIMEOUT", "CONNECTION_WRITE_TIMEOUT", "CONNECTION_LIMIT_REACHED", "TLS_PROTOCOL_ERROR",
                "TLS_CERTIFICATE_ERROR", "TLS_ALERT_RECEIVED", "HTTP_REQUEST_DENIED", "HTTP_REQUEST_LENGTH_REQUIRED",
                "HTTP_REQUEST_BODY_SIZE", "HTTP_REQUEST_METHOD_INVALID", "HTTP_REQUEST_URI_INVALID", "HTTP_REQUEST_URI_TOO_LONG",
                "HTTP_REQUEST_HEADER_SECTION_SIZE", "HTTP_REQUEST_HEADER_SIZE", "HTTP_REQUEST_TRAILER_SECTION_SIZE",
                "HTTP_REQUEST_TRAILER_SIZE", "HTTP_RESPONSE_INCOMPLETE", "HTTP_RESPONSE_HEADER_SECTION_SIZE",
                "HTTP_RESPONSE_HEADER_SIZE", "HTTP_RESPONSE_BODY_SIZE", "HTTP_RESPONSE_TRAILER_SECTION_SIZE",
                "HTTP_RESPONSE_TRAILER_SIZE", "HTTP_RESPONSE_TRANSFER_CODING", "HTTP_RESPONSE_CONTENT_CODING",
                "HTTP_RESPONSE_TIMEOUT", "HTTP_UPGRADE_FAILED", "HTTP_PROTOCOL_ERROR", "LOOP_DETECTED", "CONFIGURATION_ERROR",
                "INTERNAL_ERROR",
            ];
            return errorCode < names.Length ? names[errorCode] : $"wasi:http error {errorCode}";
        }

        // Writes the content of a request to its stream. It can go on after the response arrived.
        private sealed class RequestBody
        {
            private readonly HttpContent? _content;
            private readonly Stream? _stream;
            private readonly int _trailers;
            private readonly CancellationTokenSource _cancellation;
            private Exception? _contentException;
            private int _users = 2;

            internal RequestBody(HttpContent? content, Stream? stream, int trailers, CancellationToken cancellationToken)
            {
                _content = content;
                _stream = stream;
                _trailers = trailers;
                _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            }

            // Cancels the call too: when the content fails, there is nothing to wait for.
            internal CancellationToken SendToken => _cancellation.Token;

            internal void Start() => _ = WriteAsync();

            internal void Cancel()
            {
                if (_users != 0)
                {
                    _cancellation.Cancel();
                }
            }

            // Called when the call has ended, and when the body has: the source is linked to a token of the caller, which
            // can outlive the request.
            internal void Release()
            {
                if (--_users == 0)
                {
                    _cancellation.Dispose();
                }
            }

            internal void ThrowIfContentFailed()
            {
                if (_contentException is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(_contentException);
                }
            }

            private async Task WriteAsync()
            {
                byte failed = 0;
                if (_content is not null)
                {
                    Debug.Assert(_stream is not null);
                    try
                    {
                        await _content.CopyToAsync(_stream, _cancellation.Token).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        failed = 1;
                        // The host stops reading when the server does not want the rest, or when the connection failed. The
                        // response or the error of the call tells which.
                        if (_stream.CanWrite && !_cancellation.IsCancellationRequested)
                        {
                            _contentException = e;
                            _cancellation.Cancel();
                        }
                    }
                    _stream.Dispose();
                }
                await CompleteAsync(_trailers, failed, Imports.RequestTrailersWrite, Imports.RequestTrailersCancelWrite, Imports.RequestTrailersDropWritable).ConfigureAwait(false);
                Release();
            }
        }

        private sealed class ResponseStream : Stream
        {
            private readonly HttpResponseMessage _message;
            private readonly Stream _body;
            private readonly int _consumed;
            private readonly RequestBody _requestBody;
            private int _trailers;
            private bool _disposed;

            internal ResponseStream(HttpResponseMessage message, Stream body, int trailers, int consumed, RequestBody requestBody)
            {
                _message = message;
                _body = body;
                _trailers = trailers;
                _consumed = consumed;
                _requestBody = requestBody;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int count = await _body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (count == 0 && !buffer.IsEmpty && _trailers != 0)
                {
                    // Only the trailers tell whether the body is complete.
                    int trailers = _trailers;
                    _trailers = 0;
                    (bool isError, byte errorCode, int fields) = await WasiAsync.ReadFuture(trailers, ResultSize, ReadTrailers,
                        Imports.ResponseTrailersRead, Imports.ResponseTrailersCancelRead, Imports.ResponseTrailersDropReadable, cancellationToken).ConfigureAwait(false);
                    if (isError)
                    {
                        throw new HttpIOException(HttpRequestError.ResponseEnded, GetErrorName(errorCode));
                    }
                    if (fields != 0)
                    {
                        foreach ((string name, string value) in TakeFields(fields))
                        {
                            _message.TrailingHeaders.TryAddWithoutValidation(name, value);
                        }
                    }
                }
                return count;
            }

            private static (bool IsError, byte ErrorCode, int Fields) ReadTrailers(nint memory)
            {
                bool isError = Marshal.ReadByte(memory) != 0;
                byte tag = Marshal.ReadByte(memory, ResultValueOffset);
                return (isError, tag, !isError && tag != 0 ? Marshal.ReadInt32(memory, ResultValueOffset + OptionPayloadOffset) : 0);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ValidateBufferArguments(buffer, offset, count);
                return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
            }

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_disposed)
                {
                    _disposed = true;
                    _body.Dispose();
                    if (_trailers != 0)
                    {
                        Imports.ResponseTrailersDropReadable(_trailers);
                        _trailers = 0;
                    }
                    _requestBody.Cancel();
                    _ = CompleteAsync(_consumed, 0, Imports.ResponseConsumedWrite, Imports.ResponseConsumedCancelWrite, Imports.ResponseConsumedDropWritable);
                }
                base.Dispose(disposing);
            }

            public override bool CanRead => !_disposed;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

#pragma warning disable SYSLIB1054 // LibraryImport does not pass WasmImportLinkage on to the import that it generates.
        private static class Imports
        {
            private const string Client = "wasi:http/client@0.3.0";
            private const string Types = "wasi:http/types@0.3.0";
            private const string RequestNewName = "[static]request.new";
            private const string ConsumeBodyName = "[static]response.consume-body";

            [DllImport(Client, EntryPoint = "[async-lower]send"), WasmImportLinkage]
            internal static extern int Send(int request, nint result);

            [DllImport(Types, EntryPoint = "[static]fields.from-list"), WasmImportLinkage]
            internal static extern void FieldsFromList(int* entries, int count, int* result);
            [DllImport(Types, EntryPoint = "[method]fields.copy-all"), WasmImportLinkage]
            internal static extern void FieldsCopyAll(int fields, int* result);
            [DllImport(Types, EntryPoint = "[resource-drop]fields"), WasmImportLinkage]
            internal static extern void FieldsDrop(int fields);

            [DllImport(Types, EntryPoint = RequestNewName), WasmImportLinkage]
            internal static extern void RequestNew(int headers, int hasContents, int contents, int trailers, int hasOptions, int options, int* result);
            [DllImport(Types, EntryPoint = "[method]request.set-method"), WasmImportLinkage]
            internal static extern int RequestSetMethod(int request, int method, byte* other, int otherLength);
            [DllImport(Types, EntryPoint = "[method]request.set-scheme"), WasmImportLinkage]
            internal static extern int RequestSetScheme(int request, int hasScheme, int scheme, byte* other, int otherLength);
            [DllImport(Types, EntryPoint = "[method]request.set-authority"), WasmImportLinkage]
            internal static extern int RequestSetAuthority(int request, int hasAuthority, byte* authority, int length);
            [DllImport(Types, EntryPoint = "[method]request.set-path-with-query"), WasmImportLinkage]
            internal static extern int RequestSetPathWithQuery(int request, int hasPath, byte* path, int length);
            [DllImport(Types, EntryPoint = "[resource-drop]request"), WasmImportLinkage]
            internal static extern void RequestDrop(int request);

            // The body: stream<u8>
            [DllImport(Types, EntryPoint = "[stream-new-0]" + RequestNewName), WasmImportLinkage]
            internal static extern long RequestBodyNew();
            [DllImport(Types, EntryPoint = "[async-lower][stream-write-0]" + RequestNewName), WasmImportLinkage]
            internal static extern int RequestBodyWrite(int stream, nint buffer, int count);
            [DllImport(Types, EntryPoint = "[stream-cancel-write-0]" + RequestNewName), WasmImportLinkage]
            internal static extern int RequestBodyCancelWrite(int stream);
            [DllImport(Types, EntryPoint = "[stream-drop-writable-0]" + RequestNewName), WasmImportLinkage]
            internal static extern void RequestBodyDropWritable(int stream);

            // The trailers: future<result<option<trailers>, error-code>>
            [DllImport(Types, EntryPoint = "[future-new-1]" + RequestNewName), WasmImportLinkage]
            internal static extern long RequestTrailersNew();
            [DllImport(Types, EntryPoint = "[async-lower][future-write-1]" + RequestNewName), WasmImportLinkage]
            internal static extern int RequestTrailersWrite(int future, nint buffer);
            [DllImport(Types, EntryPoint = "[future-cancel-write-1]" + RequestNewName), WasmImportLinkage]
            internal static extern int RequestTrailersCancelWrite(int future);
            [DllImport(Types, EntryPoint = "[future-drop-writable-1]" + RequestNewName), WasmImportLinkage]
            internal static extern void RequestTrailersDropWritable(int future);

            // How sending ended: future<result<_, error-code>>
            [DllImport(Types, EntryPoint = "[future-drop-readable-2]" + RequestNewName), WasmImportLinkage]
            internal static extern void RequestSentDropReadable(int future);

            [DllImport(Types, EntryPoint = "[method]response.get-status-code"), WasmImportLinkage]
            internal static extern int ResponseGetStatusCode(int response);
            [DllImport(Types, EntryPoint = "[method]response.get-headers"), WasmImportLinkage]
            internal static extern int ResponseGetHeaders(int response);
            [DllImport(Types, EntryPoint = ConsumeBodyName), WasmImportLinkage]
            internal static extern void ResponseConsumeBody(int response, int consumed, int* result);

            // How the caller dealt with the body: future<result<_, error-code>>
            [DllImport(Types, EntryPoint = "[future-new-0]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern long ResponseConsumedNew();
            [DllImport(Types, EntryPoint = "[async-lower][future-write-0]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int ResponseConsumedWrite(int future, nint buffer);
            [DllImport(Types, EntryPoint = "[future-cancel-write-0]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int ResponseConsumedCancelWrite(int future);
            [DllImport(Types, EntryPoint = "[future-drop-writable-0]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern void ResponseConsumedDropWritable(int future);

            // The body: stream<u8>
            [DllImport(Types, EntryPoint = "[async-lower][stream-read-1]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int ResponseBodyRead(int stream, nint buffer, int count);
            [DllImport(Types, EntryPoint = "[stream-cancel-read-1]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int ResponseBodyCancelRead(int stream);
            [DllImport(Types, EntryPoint = "[stream-drop-readable-1]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern void ResponseBodyDropReadable(int stream);

            // The trailers: future<result<option<trailers>, error-code>>
            [DllImport(Types, EntryPoint = "[async-lower][future-read-2]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int ResponseTrailersRead(int future, nint buffer);
            [DllImport(Types, EntryPoint = "[future-cancel-read-2]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern int ResponseTrailersCancelRead(int future);
            [DllImport(Types, EntryPoint = "[future-drop-readable-2]" + ConsumeBodyName), WasmImportLinkage]
            internal static extern void ResponseTrailersDropReadable(int future);
        }
#pragma warning restore SYSLIB1054
    }
}
