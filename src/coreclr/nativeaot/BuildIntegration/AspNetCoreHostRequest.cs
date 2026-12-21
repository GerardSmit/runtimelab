// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// A request of an ASP.NET Core server that gets its requests from the host instead of listening, compiled into the
// application with one of the servers that use it: "JSHostServer.cs" and "WasiHttpServer.cs".

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace NativeAot.AspNetCore
{
    /// <summary>
    /// Runs the application for one request. The response starts on the first write or flush, or when the request ends;
    /// the derived class hands its status, headers and body to the host.
    /// </summary>
    internal abstract class HostRequest : IHttpResponseFeature, IHttpRequestLifetimeFeature, IHttpRequestBodyDetectionFeature, IHttpBodyControlFeature
    {
        private readonly FeatureCollection _features = new();
        private readonly ResponseStream _stream;
        private readonly StreamResponseBodyFeature _body;
        private readonly CancellationTokenSource _aborted = new();
        private List<(Func<object, Task> Callback, object State)>? _onStarting;
        private List<(Func<object, Task> Callback, object State)>? _onCompleted;
        private Stream? _responseBody;
        private bool _hasStarted;

        // "body" is null for a request without a body.
        protected HostRequest(string method, Uri uri, HeaderDictionary requestHeaders, Stream? body)
        {
            if (!requestHeaders.ContainsKey("Host"))
            {
                requestHeaders["Host"] = uri.Authority;
            }
            HttpRequestFeature request = new()
            {
                Protocol = "HTTP/1.1",
                Method = method,
                Scheme = uri.Scheme,
                PathBase = "",
                Path = PathString.FromUriComponent(uri).Value ?? "/",
                QueryString = uri.Query,
                RawTarget = uri.PathAndQuery,
                Headers = requestHeaders,
                Body = body ?? Stream.Null,
            };
            CanHaveBody = body is not null;
            RequestAborted = _aborted.Token;
            _stream = new ResponseStream(this);
            _body = new StreamResponseBodyFeature(_stream);

            _features.Set<IHttpRequestFeature>(request);
            _features.Set<IHttpResponseFeature>(this);
            _features.Set<IHttpResponseBodyFeature>(_body);
            _features.Set<IHttpRequestLifetimeFeature>(this);
            _features.Set<IHttpRequestBodyDetectionFeature>(this);
            _features.Set<IHttpBodyControlFeature>(this);
        }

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

        // Hands the status and headers to the host. When it fails, the response has not started.
        protected abstract void OnStarted();

        // Hands a write of the application to the host at once, as Kestrel sends it: a writer such as
        // HttpResponseStreamWriter writes to the body when it is flushed, without flushing the body.
        protected abstract ValueTask WriteBodyAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

        protected abstract void WriteBody(ReadOnlySpan<byte> data);

        // Ends the body, with the error of a request that failed after its response had started.
        protected abstract ValueTask EndBodyAsync(Exception? error);

        public void OnStarting(Func<object, Task> callback, object state)
        {
            if (_hasStarted)
            {
                throw new InvalidOperationException("The response has already started.");
            }
            (_onStarting ??= new()).Add((callback, state));
        }

        public void OnCompleted(Func<object, Task> callback, object state) => (_onCompleted ??= new()).Add((callback, state));

        public virtual void Abort() => _aborted.Cancel();

        public async Task ProcessAsync<TContext>(IHttpApplication<TContext> application) where TContext : notnull
        {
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
            await EndBodyAsync(failedAfterStart ? error : null);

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
        private async Task StartAsync()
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
            OnStarted();
            _hasStarted = true;
        }

        // The body of the response, as the application writes it (through StreamResponseBodyFeature).
        private sealed class ResponseStream : Stream
        {
            private readonly HostRequest _request;

            public ResponseStream(HostRequest request) => _request = request;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await _request.StartAsync();
                await _request.WriteBodyAsync(buffer, cancellationToken);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override Task FlushAsync(CancellationToken cancellationToken) => _request.StartAsync();

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                StartSynchronously();
                _request.WriteBody(buffer);
            }

            public override void Flush() => StartSynchronously();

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
