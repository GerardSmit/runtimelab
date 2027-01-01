// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The ASP.NET Core server of a WASI application. With WasiAspNetCoreServer, the application is a component that exports
// the "wasi:http" handler, which hosts such as "wasmtime serve" call for each request. Kestrel cannot run there: the host
// has the connections. This file has the server and the handler of WASI preview 2, with the bindings of the HttpClient
// handler (System.Net.Http), and WasiHttpServer.Preview3.cs the one of preview 3. See
// docs/using-nativeaot/aspnetcore-server.md.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NativeAot.AspNetCore;
using WasiHttpWorld;
using static WasiHttpWorld.wit.Imports.wasi.http.v0_2_8.ITypesImports;
using static WasiHttpWorld.wit.Imports.wasi.io.v0_2_8.IPollImports;
using static WasiHttpWorld.wit.Imports.wasi.io.v0_2_8.IStreamsImports;

namespace Wasi.AspNetCore
{
    /// <summary>
    /// A server that does not listen: the WASI host calls the exported handler with each request. The first call of an
    /// instance runs Main, up to where it starts the server.
    /// </summary>
    internal sealed partial class WasiHttpServer : IServer
    {
        private static readonly TaskCompletionSource s_started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static WasiHttpServer? s_current;
        private static Task? s_applicationStart;
        private static bool s_stopped;

        // Whether the code belongs to Main or was started by it, in contrast to the code of the requests.
        private static readonly AsyncLocal<bool> s_isMain = new();
        // What Main waited for when its blocking wait was ended.
        private static Task? s_mainWait;
        private const string MainWaitMessage =
            "Main blocks the only thread of the WASI application, whose host calls it for each request. Use await instead of a synchronous wait, such as 'await app.RunAsync()'.";

        // Runs Main; the application sets it when it is initialized.
        internal static Func<Task<int>>? EntryPoint { get; set; }

        // WasiVersion=p3: the switch of the event loop in CoreLib, which the build always passes. The compiler removes the
        // handler of the other version, with its imports, from the methods that test it.
        [FeatureSwitchDefinition("System.Threading.WasiAsyncEventLoop.IsSupported")]
        private static bool IsPreview3 => AppContext.TryGetSwitch("System.Threading.WasiAsyncEventLoop.IsSupported", out bool isSupported) && isSupported;

        private Func<HostRequest, Task>? _process;

        public IFeatureCollection Features { get; } = new FeatureCollection();

        public static void AddTo(IServiceCollection services) => services
            .AddSingleton<IServer, WasiHttpServer>()
            .AddSingleton<IPostConfigureOptions<KeyManagementOptions>, DataProtectionKeyOptions>();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull
        {
            _process = request => request.ProcessAsync(application);
            s_current = this;
            s_started.TrySetResult();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (s_current == this)
            {
                s_current = null;
                s_stopped = true;
            }
            return Task.CompletedTask;
        }

        public void Dispose() => StopAsync(CancellationToken.None);

        // The host does not call into the instance again before this returns, so it returns once the response has been
        // written. Work that the application leaves running continues during the next request of the instance.
        [UnmanagedCallersOnly(EntryPoint = "wasi:http/incoming-handler@0.2.8#handle")]
        private static void Handle(int request, int responseOutparam)
        {
            if (IsPreview3)
            {
                return;
            }
            PollWasiEventLoopUntilResolvedVoid(null, HandleAsync(
                new IncomingRequest(new IncomingRequest.THandle(request)),
                new ResponseOutparam(new ResponseOutparam.THandle(responseOutparam))));
        }

        private static async Task HandleAsync(IncomingRequest request, ResponseOutparam responseOutparam)
        {
            await EnsureApplicationStartedAsync();

            using (request)
            {
                WasiHttpServer? server = s_current;
                WasiHttpRequest? hostRequest = null;
                if (server is not null)
                {
                    try
                    {
                        hostRequest = WasiHttpRequest.Create(request, responseOutparam);
                    }
                    catch (UriFormatException)
                    {
                    }
                }
                if (hostRequest is null)
                {
                    // The application has stopped its host, or the request has no valid address.
                    OutgoingResponse response = new(new Fields());
                    response.SetStatusCode((ushort)(server is null ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status400BadRequest));
                    ResponseOutparam.Set(responseOutparam, Result<OutgoingResponse, ErrorCode>.Ok(response));
                    return;
                }
                using (hostRequest)
                {
                    await server!._process!(hostRequest);
                }
            }
        }

        // The first request starts the application, and on preview 3 the others that come in meanwhile wait for it too.
        private static Task EnsureApplicationStartedAsync() => s_applicationStart ??= StartApplicationAsync();

        internal static Uri CreateUri(string? scheme, string? authority, string? path, HeaderDictionary headers)
        {
            if (string.IsNullOrEmpty(authority))
            {
                authority = headers.TryGetValue("Host", out StringValues host) && host.Count > 0 ? host.ToString() : "localhost";
            }
            return new Uri($"{scheme ?? "http"}://{authority}{(path is not null && path.StartsWith('/') ? path : "/")}");
        }

        // The host tells no request without a body apart from one with an empty body: without a length, the methods that
        // usually have one are taken to have one.
        internal static bool CanHaveBody(string method, HeaderDictionary headers)
            => headers.ContentLength is long length ? length != 0
                : !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsDelete(method)
                    || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method) || HttpMethods.IsConnect(method));

        // Runs Main until it has started the server. It can go on after that, waiting for the host to stop (RunAsync).
        private static async Task StartApplicationAsync()
        {
            Func<Task<int>> entryPoint = EntryPoint
                ?? throw new InvalidOperationException("The application was built without WasiAspNetCoreServer.");
            BlockingWaitHook(null) = OnBlockingWait;
            s_isMain.Value = true;
            Task<int> main = entryPoint();
            s_isMain.Value = false;

            await Task.WhenAny(main, s_started.Task);
            if (!main.IsCompleted)
            {
                _ = main.ContinueWith(static task => { if (!IsEndOfMainWait(task)) { Environment.FailFast("Main failed after it had started the server.", task.Exception!.InnerException); } },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return;
            }

            if (!IsEndOfMainWait(main))
            {
                await main;
            }
            if (!s_started.Task.IsCompleted && s_mainWait is not null)
            {
                // Main waits for the start of the host, or for work before it, which goes on without Main.
                if (await Task.WhenAny(s_started.Task, s_mainWait) == s_mainWait)
                {
                    await s_mainWait;
                    throw new InvalidOperationException(MainWaitMessage);
                }
            }
            if (!s_started.Task.IsCompleted)
            {
                throw new InvalidOperationException("Main returned without starting an ASP.NET Core host with UseWasiHttpServer.");
            }
        }

        // "app.Run()" blocks until the host stops, which a call of the WASI host cannot do. But the task it waits for goes on
        // without it, so the wait ends with an exception that leaves Main, and the application runs as with
        // "await app.RunAsync()". Nothing tells what Main waits for: when that completes before the host has stopped, it
        // was something else, and Main has not done the rest of its work.
        private static Action? OnBlockingWait(Task task)
        {
            if (!s_isMain.Value)
            {
                return null;
            }
            if (!IsPreview3 || s_started.Task.IsCompleted)
            {
                EndMainWait(task);
            }
            // On preview 3, Main can wait for its own work until the server has started.
            return () =>
            {
                if (s_started.Task.IsCompleted)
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
                if (s_started.Task.IsCompleted && !s_stopped)
                {
                    Environment.FailFast(MainWaitMessage);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            // The exception that tools use to leave Main once the host is there. A catch block that logs fatal errors leaves it out.
            throw new HostAbortedException(MainWaitMessage);
        }

        private static bool IsEndOfMainWait(Task main) => s_mainWait is not null && main.Exception?.InnerException is HostAbortedException;

        [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_hook")]
        private static extern ref Func<Task, Action?>? BlockingWaitHook([UnsafeAccessorType("System.Threading.WasiBlockingWait, System.Private.CoreLib")] object? type);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "PollWasiEventLoopUntilResolvedVoid")]
        private static extern void PollWasiEventLoopUntilResolvedVoid(Thread? thread, Task mainTask);
    }

    internal sealed class WasiHttpRequest : HostRequest, IDisposable
    {
        private readonly ResponseOutparam _responseOutparam;
        private readonly RequestStream? _requestBody;
        private readonly bool _isHead;
        // Cancels the waits on the streams, whose pollables have to be dropped before the streams.
        private readonly CancellationTokenSource _closed = new();
        private OutgoingBody? _body;
        private OutputStream? _output;

        private WasiHttpRequest(string method, Uri uri, HeaderDictionary headers, RequestStream? body, ResponseOutparam responseOutparam)
            : base(method, uri, headers, body)
        {
            _responseOutparam = responseOutparam;
            _isHead = HttpMethods.IsHead(method);
            _requestBody = body;
            if (body is not null)
            {
                body.Request = this;
            }
        }

        public static WasiHttpRequest Create(IncomingRequest request, ResponseOutparam responseOutparam)
        {
            string method = GetMethod(request.Method());
            HeaderDictionary headers = new();
            using (Fields fields = request.Headers())
            {
                foreach ((string name, byte[] value) in fields.Entries())
                {
                    headers.Append(name, Encoding.UTF8.GetString(value));
                }
            }

            string? scheme = request.Scheme() is { } s ? s.Tag switch
            {
                Scheme.Tags.Http => "http",
                Scheme.Tags.Https => "https",
                _ => s.AsOther
            } : null;
            Uri uri = WasiHttpServer.CreateUri(scheme, request.Authority(), request.PathWithQuery(), headers);
            return new WasiHttpRequest(method, uri, headers, WasiHttpServer.CanHaveBody(method, headers) ? new RequestStream(request) : null, responseOutparam);
        }

        private static string GetMethod(Method method) => method.Tag switch
        {
            Method.Tags.Get => HttpMethods.Get,
            Method.Tags.Head => HttpMethods.Head,
            Method.Tags.Post => HttpMethods.Post,
            Method.Tags.Put => HttpMethods.Put,
            Method.Tags.Delete => HttpMethods.Delete,
            Method.Tags.Connect => HttpMethods.Connect,
            Method.Tags.Options => HttpMethods.Options,
            Method.Tags.Trace => HttpMethods.Trace,
            Method.Tags.Patch => HttpMethods.Patch,
            _ => method.AsOther
        };

        protected override void OnStarted()
        {
            Fields fields = new();
            foreach (KeyValuePair<string, StringValues> header in Headers)
            {
                foreach (string? value in header.Value)
                {
                    try
                    {
                        fields.Append(header.Key, Encoding.UTF8.GetBytes(value ?? ""));
                    }
                    catch (WitException ex) when (ex.Value is HeaderError { Tag: HeaderError.Tags.Forbidden })
                    {
                        // A header of the connection (Connection, Transfer-Encoding), which is the host's.
                    }
                    catch (WitException ex)
                    {
                        fields.Dispose();
                        throw new InvalidOperationException($"The host does not accept the response header '{header.Key}'.", ex);
                    }
                }
            }

            OutgoingResponse response = new(fields);
            try
            {
                response.SetStatusCode(checked((ushort)StatusCode));
            }
            catch (Exception ex) when (ex is WitException or OverflowException)
            {
                response.Dispose();
                throw new InvalidOperationException($"The host does not accept the status code {StatusCode}.", ex);
            }
            // A response that never has a body can still tell the length of one, which the host would check.
            if (!_isHead && StatusCode is not (StatusCodes.Status204NoContent or StatusCodes.Status304NotModified))
            {
                _body = response.Body();
                _output = _body.Write();
            }
            ResponseOutparam.Set(_responseOutparam, Result<OutgoingResponse, ErrorCode>.Ok(response));
        }

        protected override async ValueTask WriteBodyAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            // Like Kestrel, a write to a client that went away does nothing.
            while (!data.IsEmpty && _output is not null)
            {
                int count = await WaitForWriteAsync(cancellationToken);
                if (count == 0)
                {
                    return;
                }
                count = Math.Min(count, data.Length);
                try
                {
                    _output.Write(AsSpan(data.Span.Slice(0, count)));
                    data = data.Slice(count);
                    if (data.IsEmpty)
                    {
                        // The next write waits for it.
                        _output.Flush();
                    }
                }
                catch (WitException ex)
                {
                    OnClientGone(ex);
                }
            }
        }

        protected override void WriteBody(ReadOnlySpan<byte> data)
        {
            // The host takes at most this much in one blocking write.
            const int MaxBlockingWrite = 4096;
            while (!data.IsEmpty && _output is not null)
            {
                int count = Math.Min(MaxBlockingWrite, data.Length);
                try
                {
                    _output.BlockingWriteAndFlush(AsSpan(data.Slice(0, count)));
                    data = data.Slice(count);
                }
                catch (WitException ex)
                {
                    OnClientGone(ex);
                }
            }
        }

        protected override async ValueTask EndBodyAsync(Exception? error)
        {
            if (error is null && _output is not null)
            {
                // The last flush.
                await WaitForWriteAsync(CancellationToken.None);
            }
            if (error is not null || _output is null)
            {
                // The host aborts the response when its body is dropped without being finished.
                CloseBody();
                return;
            }
            _output.Dispose();
            _output = null;
            OutgoingBody body = _body!;
            _body = null;
            try
            {
                OutgoingBody.Finish(body, null);
            }
            catch (WitException ex)
            {
                // The body does not have the length its header says. The response has already been sent, so tell the log.
                Console.Error.WriteLine($"The host could not finish the response: {(ex.Value is ErrorCode { Tag: ErrorCode.Tags.HttpResponseBodySize } ? "its body does not have the length of the Content-Length header" : ex.Value)}.");
            }
        }

        // The number of bytes the host takes now, or 0 when the client went away.
        private async ValueTask<int> WaitForWriteAsync(CancellationToken cancellationToken)
        {
            while (_output is not null)
            {
                Pollable pollable;
                try
                {
                    ulong count = _output.CheckWrite();
                    if (count != 0)
                    {
                        return (int)Math.Min(count, int.MaxValue);
                    }
                    pollable = _output.Subscribe();
                }
                catch (WitException ex)
                {
                    OnClientGone(ex);
                    return 0;
                }
                try
                {
                    await WaitAsync(pollable, cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The application aborted the request.
                    return 0;
                }
            }
            return 0;
        }

        // The import does not write to the data.
        private static Span<byte> AsSpan(ReadOnlySpan<byte> data) => MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(data), data.Length);

        private void OnClientGone(WitException exception)
        {
            DisposeError(exception);
            Abort();
        }

        // The error resource of a failed stream is a child of it.
        private static void DisposeError(WitException exception)
        {
            if (exception.Value is StreamError { Tag: StreamError.Tags.LastOperationFailed } error)
            {
                error.AsLastOperationFailed.Dispose();
            }
        }

        public override void Abort()
        {
            CloseBody();
            base.Abort();
        }

        private void CloseBody()
        {
            _closed.Cancel();
            _output?.Dispose();
            _output = null;
            _body?.Dispose();
            _body = null;
        }

        public void Dispose()
        {
            CloseBody();
            _requestBody?.Close();
        }

        private async Task WaitAsync(Pollable pollable, CancellationToken cancellationToken)
        {
            // The event loop takes over the pollable.
            int handle = pollable.Handle;
            pollable.Handle = 0;
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
            await RegisterWasiPollableHandle(null, handle, true, linked.Token);
        }

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "RegisterWasiPollableHandle")]
        private static extern Task RegisterWasiPollableHandle(Thread? thread, int handle, bool ownsPollable, CancellationToken cancellationToken);

        // The body of the request, read from the host as the application reads it.
        private sealed class RequestStream : Stream
        {
            private readonly IncomingRequest _incomingRequest;
            private IncomingBody? _body;
            private InputStream? _input;
            private bool _ended;

            public RequestStream(IncomingRequest incomingRequest) => _incomingRequest = incomingRequest;

            public WasiHttpRequest Request { get; set; } = null!;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (buffer.IsEmpty || !TryRead(buffer.Span, blocking: false, out int count))
                    {
                        return 0;
                    }
                    if (count != 0)
                    {
                        return count;
                    }
                    await Request.WaitAsync(_input!.Subscribe(), cancellationToken);
                }
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                if (!Request.AllowSynchronousIO)
                {
                    throw new InvalidOperationException("Synchronous operations are disallowed. Call ReadAsync or set AllowSynchronousIO to true instead.");
                }
                int count = 0;
                while (!buffer.IsEmpty && TryRead(buffer, blocking: true, out count) && count == 0)
                {
                }
                return count;
            }

            // False at the end of the body. A read that does not block can have no data yet.
            private bool TryRead(Span<byte> buffer, bool blocking, out int count)
            {
                const int MaxRead = 64 * 1024;
                count = 0;
                if (_ended)
                {
                    return false;
                }
                if (_input is null)
                {
                    _body = _incomingRequest.Consume();
                    _input = _body.Stream();
                }
                try
                {
                    ulong length = (ulong)Math.Min(buffer.Length, MaxRead);
                    byte[] data = blocking ? _input.BlockingRead(length) : _input.Read(length);
                    data.CopyTo(buffer);
                    count = data.Length;
                    return true;
                }
                catch (WitException ex)
                {
                    _ended = true;
                    if (ex.Value is StreamError { Tag: StreamError.Tags.Closed })
                    {
                        return false;
                    }
                    Request.OnClientGone(ex);
                    throw new IOException("The client closed the connection before the end of the request body.", ex);
                }
            }

            protected override void Dispose(bool disposing)
            {
                _ended = true;
                _input?.Dispose();
                _input = null;
                _body?.Dispose();
                _body = null;
                base.Dispose(disposing);
            }

            public override void Flush() { }
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
