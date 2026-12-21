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
using NativeAot.AspNetCore;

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

    // Keeps what the application writes until the host reads it.
    internal sealed class JSHostRequest : HostRequest
    {
        private readonly object _lock = new();
        private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Queue<byte[]> _chunks = new();
        private TaskCompletionSource<bool>? _reader;
        private bool _ended;
        private Exception? _error;

        public JSHostRequest(int id, string method, string url, string[] headers, byte[]? body)
            : base(method, new Uri(url), GetRequestHeaders(headers), body is null ? null : new MemoryStream(body, writable: false))
        {
            Id = id;
        }

        public int Id { get; }

        // Completes with the id when the response starts.
        public Task<int> Started => _started.Task;

        private static HeaderDictionary GetRequestHeaders(string[] headers)
        {
            HeaderDictionary requestHeaders = new();
            for (int i = 0; i + 1 < headers.Length; i += 2)
            {
                requestHeaders.Append(headers[i], headers[i + 1]);
            }
            return requestHeaders;
        }

        public override void Abort()
        {
            lock (_lock)
            {
                _ended = true;
                _chunks.Clear();
                _reader?.TrySetResult(false);
                _reader = null;
            }
            _started.TrySetResult(Id);
            base.Abort();
        }

        protected override void OnStarted() => _started.TrySetResult(Id);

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

        protected override ValueTask WriteBodyAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            WriteBody(data.Span);
            return ValueTask.CompletedTask;
        }

        protected override void WriteBody(ReadOnlySpan<byte> data)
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

        protected override ValueTask EndBodyAsync(Exception? error)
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
            return ValueTask.CompletedTask;
        }
    }
}
