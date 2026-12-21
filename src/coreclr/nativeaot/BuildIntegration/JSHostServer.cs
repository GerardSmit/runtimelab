// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The ASP.NET Core server of an application that runs in a JavaScript host (Node.js, Cloudflare Workers), compiled
// into the application when it sets DotNetJsAspNetCoreServer to true. The host owns the connections and hands each
// request in through the [JSExport] methods below; "dotnet.aspnetcore.js" connects them to the fetch handler of a
// Worker and to the "http" module of Node.js. Kestrel cannot run there: the runtime has one thread, and the host has
// the only socket. See docs/using-nativeaot/aspnetcore-server.md.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace DotNetJs.AspNetCore
{
    [SupportedOSPlatform("browser")]
    internal static class JSHostServerExtensions
    {
        /// <summary>Serves the application to the requests of its JavaScript host ("dotnet.aspnetcore.js").</summary>
        public static IWebHostBuilder UseJSHostServer(this IWebHostBuilder builder)
            => builder.ConfigureServices(services => services.AddSingleton<IServer, JSHostServer>());
    }

    /// <summary>
    /// A server that does not listen: the JavaScript host hands each request in, and reads the response back as it is
    /// written. The status and headers are given to the host when the response starts (on the first write or flush, or
    /// when the request ends), and the body in the chunks the application flushes.
    /// </summary>
    [SupportedOSPlatform("browser")]
    internal sealed partial class JSHostServer : IServer
    {
        private static readonly object s_lock = new();
        private static readonly Dictionary<int, JSHostRequest> s_requests = new();
        private static JSHostServer? s_current;
        private static int s_lastId;

        private Func<JSHostRequest, Task>? _process;

        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull
        {
            _process = request => request.ProcessAsync(application);
            s_current = this;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (s_current == this)
            {
                s_current = null;
            }
            return Task.CompletedTask;
        }

        public void Dispose() => StopAsync(CancellationToken.None);

        // Starts a request. "headers" holds names and values in turn, like the raw headers of Node.js; "body" is null
        // for a request without a body. The result is the id of the request, once its response has started.
        [JSExport]
        internal static Task<int> BeginRequestAsync(string method, string url, string[] headers, byte[]? body)
        {
            JSHostServer server = s_current
                ?? throw new InvalidOperationException("The application has not started an ASP.NET Core host with UseJSHostServer.");
            JSHostRequest request;
            lock (s_lock)
            {
                request = new JSHostRequest(++s_lastId, method, url, headers, body);
                s_requests.Add(request.Id, request);
            }
            _ = server._process!(request);
            return request.Started;
        }

        // The status code of the response, then the names and values of its headers in turn.
        [JSExport]
        internal static string[] GetResponseHead(int id) => Get(id).GetHead();

        // Waits for the next chunk of the body: true when there is one (TakeResponseChunk), false at the end.
        [JSExport]
        internal static Task<bool> ReadResponseAsync(int id) => Get(id).ReadAsync();

        [JSExport]
        internal static byte[] TakeResponseChunk(int id) => Get(id).TakeChunk();

        // Ends a request: after its body was read to the end, or to abort it when the client went away.
        [JSExport]
        internal static void EndRequest(int id)
        {
            JSHostRequest? request;
            lock (s_lock)
            {
                s_requests.Remove(id, out request);
            }
            request?.Abort();
        }

        private static JSHostRequest Get(int id)
        {
            lock (s_lock)
            {
                return s_requests.TryGetValue(id, out JSHostRequest? request) ? request
                    : throw new InvalidOperationException($"There is no request {id}.");
            }
        }
    }

    internal sealed class JSHostRequest : IHttpResponseFeature, IHttpRequestLifetimeFeature, IHttpRequestBodyDetectionFeature, IHttpBodyControlFeature
    {
        private readonly object _lock = new();
        private readonly FeatureCollection _features = new();
        private readonly HttpRequestFeature _request;
        private readonly ResponseStream _stream;
        private readonly StreamResponseBodyFeature _body;
        private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _aborted = new();
        private readonly Queue<byte[]> _chunks = new();
        private List<(Func<object, Task> Callback, object State)>? _onStarting;
        private List<(Func<object, Task> Callback, object State)>? _onCompleted;
        private Stream? _responseBody;
        private TaskCompletionSource<bool>? _reader;
        private bool _hasStarted;
        private bool _ended;
        private Exception? _error;

        public JSHostRequest(int id, string method, string url, string[] headers, byte[]? body)
        {
            Id = id;
            Uri uri = new(url);
            HeaderDictionary requestHeaders = new();
            for (int i = 0; i + 1 < headers.Length; i += 2)
            {
                requestHeaders.Append(headers[i], headers[i + 1]);
            }
            if (!requestHeaders.ContainsKey("Host"))
            {
                requestHeaders["Host"] = uri.Authority;
            }
            _request = new HttpRequestFeature
            {
                Protocol = "HTTP/1.1",
                Method = method,
                Scheme = uri.Scheme,
                PathBase = "",
                Path = PathString.FromUriComponent(uri).Value ?? "/",
                QueryString = uri.Query,
                RawTarget = uri.PathAndQuery,
                Headers = requestHeaders,
                Body = body is null ? Stream.Null : new MemoryStream(body, writable: false),
            };
            CanHaveBody = body is not null;
            _stream = new ResponseStream(this);
            _body = new StreamResponseBodyFeature(_stream);

            _features.Set<IHttpRequestFeature>(_request);
            _features.Set<IHttpResponseFeature>(this);
            _features.Set<IHttpResponseBodyFeature>(_body);
            _features.Set<IHttpRequestLifetimeFeature>(this);
            _features.Set<IHttpRequestBodyDetectionFeature>(this);
            _features.Set<IHttpBodyControlFeature>(this);
        }

        public int Id { get; }

        // Completes with the id when the response starts.
        public Task<int> Started => _started.Task;

        public int StatusCode { get; set; } = 200;

        public string? ReasonPhrase { get; set; }

        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

        public Stream Body
        {
            get => _responseBody ?? _stream;
            set => _responseBody = value;
        }

        public bool HasStarted => _hasStarted;

        public CancellationToken RequestAborted { get; set; }

        public bool CanHaveBody { get; }

        public bool AllowSynchronousIO { get; set; }

        public void OnStarting(Func<object, Task> callback, object state)
        {
            if (_hasStarted)
            {
                throw new InvalidOperationException("The response has already started.");
            }
            (_onStarting ??= new()).Add((callback, state));
        }

        public void OnCompleted(Func<object, Task> callback, object state) => (_onCompleted ??= new()).Add((callback, state));

        public void Abort()
        {
            lock (_lock)
            {
                _ended = true;
                _chunks.Clear();
                _reader?.TrySetResult(false);
                _reader = null;
            }
            _started.TrySetResult(Id);
            _aborted.Cancel();
        }

        public async Task ProcessAsync<TContext>(IHttpApplication<TContext> application) where TContext : notnull
        {
            RequestAborted = _aborted.Token;
            TContext context = application.CreateContext(_features);
            Exception? error = null;
            bool failedAfterStart = false;
            try
            {
                await application.ProcessRequestAsync(context);
                await _body.CompleteAsync();
            }
            catch (Exception ex)
            {
                error = ex;
                failedAfterStart = _hasStarted;
                if (!_hasStarted)
                {
                    // Like Kestrel: the response of a request that failed before it started is an empty 500.
                    StatusCode = StatusCodes.Status500InternalServerError;
                    ReasonPhrase = null;
                    Headers.Clear();
                    await StartAsync();
                }
            }
            // A body that has started ends with the error; the empty 500 ends normally.
            End(failedAfterStart ? error : null);

            if (_onCompleted is not null)
            {
                for (int i = _onCompleted.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        await _onCompleted[i].Callback(_onCompleted[i].State);
                    }
                    catch (Exception ex)
                    {
                        error ??= ex;
                    }
                }
            }
            application.DisposeContext(context, error);
        }

        // Runs the callbacks the application registered for the start of the response, which can still set headers,
        // then hands the status and headers to the host.
        public async Task StartAsync()
        {
            if (_hasStarted)
            {
                return;
            }
            // Taken first, so that a callback that fails runs only once: the response is then the 500 of the failure.
            List<(Func<object, Task> Callback, object State)>? onStarting = _onStarting;
            _onStarting = null;
            if (onStarting is not null)
            {
                for (int i = onStarting.Count - 1; i >= 0; i--)
                {
                    await onStarting[i].Callback(onStarting[i].State);
                }
            }
            _hasStarted = true;
            _started.TrySetResult(Id);
        }

        public string[] GetHead()
        {
            List<string> head = new() { StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            foreach (KeyValuePair<string, StringValues> header in Headers)
            {
                foreach (string? value in header.Value)
                {
                    head.Add(header.Key);
                    head.Add(value ?? "");
                }
            }
            return head.ToArray();
        }

        public Task<bool> ReadAsync()
        {
            lock (_lock)
            {
                if (_chunks.Count > 0)
                {
                    return Task.FromResult(true);
                }
                if (_ended)
                {
                    return _error is null ? Task.FromResult(false) : Task.FromException<bool>(_error);
                }
                _reader = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _reader.Task;
            }
        }

        // Everything written since the last call, as one chunk: the host reads less often than the application writes.
        public byte[] TakeChunk()
        {
            lock (_lock)
            {
                if (_chunks.Count <= 1)
                {
                    return _chunks.Count == 1 ? _chunks.Dequeue() : Array.Empty<byte>();
                }
                int length = 0;
                foreach (byte[] chunk in _chunks)
                {
                    length += chunk.Length;
                }
                byte[] all = new byte[length];
                int offset = 0;
                while (_chunks.Count > 0)
                {
                    byte[] chunk = _chunks.Dequeue();
                    chunk.CopyTo(all, offset);
                    offset += chunk.Length;
                }
                return all;
            }
        }

        // Hands a write of the application to the host at once, as Kestrel sends it: a writer such as
        // HttpResponseStreamWriter writes to the body when it is flushed, without flushing the body.
        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }
            byte[] chunk = data.ToArray();
            lock (_lock)
            {
                if (_ended)
                {
                    return;
                }
                _chunks.Enqueue(chunk);
                _reader?.TrySetResult(true);
                _reader = null;
            }
        }

        private void End(Exception? error)
        {
            lock (_lock)
            {
                _ended = true;
                _error = error;
                if (_reader is not null)
                {
                    if (error is null)
                    {
                        _reader.TrySetResult(false);
                    }
                    else
                    {
                        _reader.TrySetException(error);
                    }
                    _reader = null;
                }
            }
        }

        // The body of the response, as the application writes it (through StreamResponseBodyFeature).
        private sealed class ResponseStream : Stream
        {
            private readonly JSHostRequest _request;

            public ResponseStream(JSHostRequest request) => _request = request;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await _request.StartAsync();
                _request.Write(buffer.Span);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async Task FlushAsync(CancellationToken cancellationToken)
            {
                await _request.StartAsync();
            }

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                StartSynchronously();
                _request.Write(buffer);
            }

            public override void Flush()
            {
                StartSynchronously();
            }

            private void StartSynchronously()
            {
                if (!_request.AllowSynchronousIO)
                {
                    throw new InvalidOperationException("Synchronous operations are disallowed. Call WriteAsync or set AllowSynchronousIO to true instead.");
                }
                // The callbacks of the start rarely wait; the runtime has one thread, so one that does cannot be waited for.
                Task start = _request.StartAsync();
                if (!start.IsCompleted)
                {
                    throw new InvalidOperationException("The response cannot start synchronously while a callback of its start is waiting.");
                }
                start.GetAwaiter().GetResult();
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
