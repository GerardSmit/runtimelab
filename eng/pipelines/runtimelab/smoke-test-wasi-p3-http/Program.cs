// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Tests the network on WASI preview 3: HttpClient on wasi:http, against the server of run.mjs, and sockets.
internal static class Program
{
    private const int Pass = 100;

    private static async Task<int> Main(string[] args)
    {
        using var client = new HttpClient { BaseAddress = new Uri(args[0]) };
        await TestGet(client);
        await TestPost(client);
        await TestStreaming(client);
        await TestConcurrency(client);
        await TestCancellation(client);
        await TestErrors(client);
        TestSynchronous(client);
        await TestSockets();
        await TestSocketLatency(int.Parse(args[1]));
        await TestSocketClient(int.Parse(args[1]));
        await TestSocketIPv6();
        await TestSocketServer();
        await TestSocketDatagrams(int.Parse(args[3]));
        if (RuntimeFeature.IsMultithreadingSupported)
        {
            TestThreads(client, int.Parse(args[1]), int.Parse(args[3]));
        }
        // Last: run.mjs checks that all of it arrived, also after the application has ended.
        await TestSocketSendAndExit(int.Parse(args[2]));

        Console.WriteLine("PASSED");
        return Pass;
    }

    private static async Task TestGet(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/get");
        request.Headers.Add("X-Name", "p3");
        using HttpResponseMessage response = await client.SendAsync(request);
        Check(response.StatusCode == HttpStatusCode.OK, $"Status {response.StatusCode}");
        Check(response.Headers.GetValues("X-Test").SelectMany(v => v.Split(", ")).SequenceEqual(["a", "b"]), "Response headers");
        Check(response.Content.Headers.ContentType?.MediaType == "text/plain", "Content-Type");
        string text = await response.Content.ReadAsStringAsync();
        Check(text == "Hello p3 from GET", text);

        using HttpResponseMessage missing = await client.GetAsync("/missing");
        Check(missing.StatusCode == HttpStatusCode.NotFound, "404");
        Check((await client.GetByteArrayAsync("/large")).Length == 1_000_000, "The large response");
        Console.WriteLine("GET: OK");
    }

    private static async Task TestPost(HttpClient client)
    {
        // A content with a known length.
        using (HttpResponseMessage response = await client.PostAsync("/echo", new StringContent("known length")))
        {
            Check(response.Headers.GetValues("X-Length").Single() == "12", "Content-Length");
            Check(await response.Content.ReadAsStringAsync() == "known length", "The echo of a string");
        }

        // One that is written in parts, with trailers in the response.
        using (HttpResponseMessage response = await client.PostAsync("/echo", new StreamedContent(5, fail: false)))
        {
            Check(response.Headers.GetValues("X-Length").Single() == "none", "The length of a streamed content");
            Check(await response.Content.ReadAsStringAsync() == "part 0;part 1;part 2;part 3;part 4;", "The echo of a streamed content");
            Check(int.Parse(response.TrailingHeaders.GetValues("X-Chunks").Single()) > 1, "The content was not streamed");
        }
        Console.WriteLine("POST: OK");
    }

    private static async Task TestStreaming(HttpClient client)
    {
        // The headers and the first part arrive before the rest, and the event loop goes on while the response is read.
        long start = Stopwatch.GetTimestamp();
        int ticks = 0;
        using var timer = new Timer(_ => ticks++, null, 10, 10);
        using HttpResponseMessage response = await client.GetAsync("/slow", HttpCompletionOption.ResponseHeadersRead);
        using Stream stream = await response.Content.ReadAsStreamAsync();
        byte[] buffer = new byte[100];
        int count = await stream.ReadAsync(buffer);
        Check(Encoding.UTF8.GetString(buffer, 0, count) == "first", "The first part");
        Check(Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(180), "The first part came with the second one");
        count = await stream.ReadAsync(buffer);
        Check(Encoding.UTF8.GetString(buffer, 0, count) == "second", "The second part");
        Check(await stream.ReadAsync(buffer) == 0, "The end of the response");
        Check(ticks > 3, $"The timer fired {ticks} times during the response");
        Console.WriteLine("Streaming: OK");
    }

    private static async Task TestConcurrency(HttpClient client)
    {
        long start = Stopwatch.GetTimestamp();
        string[] responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.GetStringAsync("/slow")));
        Check(responses.All(r => r == "firstsecond"), "Concurrent responses");
        Check(Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(800), "The requests did not run at the same time");
        Console.WriteLine("Concurrent requests: OK");
    }

    private static async Task TestCancellation(HttpClient client)
    {
        using var source = new CancellationTokenSource(100);
        try
        {
            await client.GetAsync("/never", source.Token);
            Check(false, "A cancelled request completed");
        }
        catch (OperationCanceledException e)
        {
            Check(e.CancellationToken == source.Token, "The token of the cancelled request");
        }

        using var impatient = new HttpClient { BaseAddress = client.BaseAddress, Timeout = TimeSpan.FromMilliseconds(100) };
        try
        {
            await impatient.GetAsync("/never");
            Check(false, "The timeout did not end the request");
        }
        catch (TaskCanceledException e) when (e.InnerException is TimeoutException)
        {
        }

        // A response that the application does not read to its end.
        (await client.GetAsync("/slow", HttpCompletionOption.ResponseHeadersRead)).Dispose();
        Console.WriteLine("Cancellation: OK");
    }

    private static async Task TestErrors(HttpClient client)
    {
        try
        {
            await client.GetAsync("http://127.0.0.1:1/");
            Check(false, "A request to a closed port completed");
        }
        catch (HttpRequestException e)
        {
            Check(e.HttpRequestError == HttpRequestError.ConnectionError, $"{e.HttpRequestError}: {e.Message}");
        }

        try
        {
            await client.GetStringAsync("/truncated");
            Check(false, "A truncated response completed");
        }
        catch (HttpRequestException)
        {
        }

        // The exception of the content is the one of the request.
        try
        {
            await client.PostAsync("/length", new StreamedContent(2, fail: true));
            Check(false, "A request with a failing content completed");
        }
        catch (InvalidOperationException e) when (e.Message == "expected")
        {
        }
        Console.WriteLine("Errors: OK");
    }

    private static void TestSynchronous(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/echo") { Content = new StringContent("synchronous") };
        using HttpResponseMessage response = client.Send(request);
        using var reader = new StreamReader(response.Content.ReadAsStream());
        Check(reader.ReadToEnd() == "synchronous", "HttpClient.Send");
        Console.WriteLine("Synchronous request: OK");
    }

    // Sockets wait for each other and for timers in one event loop, so none of them may block it.
    private static async Task TestSockets()
    {
        int ticks = 0;
        using var timer = new Timer(_ => ticks++, null, 10, 10);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<TcpClient> accept = listener.AcceptTcpClientAsync();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using TcpClient server = await accept;

        byte[] data = new byte[300_000];
        new Random(1).NextBytes(data);
        byte[] received = new byte[data.Length];
        Task send = client.GetStream().WriteAsync(data).AsTask();
        await server.GetStream().ReadExactlyAsync(received);
        await send;
        Check(received.AsSpan().SequenceEqual(data), "The data of the TCP connection");

        // A read that waits does not hold up the timer.
        int ticksBefore = ticks;
        ValueTask<int> read = client.GetStream().ReadAsync(received);
        await Task.Delay(150);
        Check(!read.IsCompleted && ticks - ticksBefore > 3, $"The timer fired {ticks - ticksBefore} times during the read");
        await server.GetStream().WriteAsync(data.AsMemory(0, 5));
        Check(await read == 5, "The read that waited");
        server.Close();
        Check(await client.GetStream().ReadAsync(received) == 0, "The end of the TCP connection");

        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        Task<UdpReceiveResult> datagram = receiver.ReceiveAsync();
        await sender.SendAsync(data.AsMemory(0, 100), (IPEndPoint)receiver.Client.LocalEndPoint!);
        Check((await datagram).Buffer.AsSpan().SequenceEqual(data.AsSpan(0, 100)), "The datagram");
        Console.WriteLine("Sockets: OK");
    }

    // The answers of another process arrive while the event loop waits. It has to notice them at once: a round trip takes
    // about 0.1 ms, and 15 ms on a Windows host if the loop only looks at the socket after a timer.
    private static async Task TestSocketLatency(int port)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream();
        byte[] message = new byte[16];
        const int Count = 200;
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < Count; i++)
        {
            await stream.WriteAsync(message);
            await stream.ReadExactlyAsync(message);
        }
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        Check(elapsed < TimeSpan.FromSeconds(1.5), $"{Count} round trips took {elapsed}");

        // A blocking wait that only the socket can end.
        await stream.WriteAsync(message);
        Check(stream.ReadAsync(message).AsTask().Result > 0, "The blocking read");
        Console.WriteLine($"Socket latency: OK ({elapsed.TotalMilliseconds / Count:F2} ms)");
    }

    // The client side of TCP is wasi:sockets 0.3. The server is the echo server of run.mjs.
    private static async Task TestSocketClient(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, 1);
            Check(false, "A connection to a closed port");
        }
        catch (SocketException e)
        {
            Check(e.SocketErrorCode == SocketError.ConnectionRefused, $"{e.SocketErrorCode} for a closed port");
        }

        // Options set before the connection, and a second attempt with the same socket.
        socket.NoDelay = true;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
        await socket.ConnectAsync(IPAddress.Loopback, port);
        Check(socket.Connected, "Connected");
        Check(socket.NoDelay, "NoDelay");
        Check((int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)! != 0, "KeepAlive");
        Check((int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)! == 30, "TcpKeepAliveTime");
        Check(socket.ReceiveBufferSize > 0, "ReceiveBufferSize");
        var local = (IPEndPoint)socket.LocalEndPoint!;
        Check(local.Port != 0 && IPAddress.IsLoopback(local.Address), $"The local end point {local}");
        Check(((IPEndPoint)socket.RemoteEndPoint!).Port == port, $"The remote end point {socket.RemoteEndPoint}");

        // Several buffers.
        byte[] received = new byte[10];
        Check(!socket.Poll(0, SelectMode.SelectRead), "Readable without data");
        Check(socket.Poll(0, SelectMode.SelectWrite), "Writable");
        int sent = await socket.SendAsync(new ArraySegment<byte>[] { new byte[] { 1, 2, 3 }, new byte[] { 4, 5 } }, SocketFlags.None);
        Check(sent == 5, $"Sent {sent} bytes from two buffers");
        // Poll and Select only look: they take no timeout without threads.
        while (!socket.Poll(0, SelectMode.SelectRead))
        {
            await Task.Delay(1);
        }
        var readable = new List<Socket> { socket };
        Socket.Select(readable, null, null, 0);
        Check(readable.Count == 1, "Select");
        Check(socket.Available > 0, "Available");
        Check(await socket.ReceiveAsync(received.AsMemory(0, 1), SocketFlags.Peek) == 1 && received[0] == 1, "Peek");
        int count = 0;
        while (count < 5)
        {
            count += await socket.ReceiveAsync(new ArraySegment<byte>[] { new(received, count, 1), new(received, count + 1, 9 - count) }, SocketFlags.None);
        }
        Check(received.AsSpan(0, 5).SequenceEqual(new byte[] { 1, 2, 3, 4, 5 }), "The data of several buffers");

        // A cancelled receive leaves the connection usable.
        using (var source = new CancellationTokenSource(50))
        {
            try
            {
                await socket.ReceiveAsync(received, source.Token);
                Check(false, "A cancelled receive completed");
            }
            catch (OperationCanceledException)
            {
            }
        }

        // A wait for data, and a wait for the task of one on the thread.
        ValueTask<int> waiting = socket.ReceiveAsync(Memory<byte>.Empty);
        await socket.SendAsync(new byte[] { 6 });
        Check(await waiting == 0, "The receive of nothing");
        Check(socket.ReceiveAsync(received.AsMemory()).AsTask().Result == 1 && received[0] == 6, "The blocking wait");

        // The end of what is sent reaches the server, which then closes its side.
        await socket.SendAsync(new byte[] { 7 });
        socket.Shutdown(SocketShutdown.Send);
        Check(await socket.ReceiveAsync(received) == 1 && received[0] == 7, "The data before the end");
        Check(await socket.ReceiveAsync(received) == 0, "The end after Shutdown");

        // Closing ends a receive that waits.
        var closed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await closed.ConnectAsync(IPAddress.Loopback, port);
        Task<int> pending = closed.ReceiveAsync(received, SocketFlags.None);
        closed.Dispose();
        try
        {
            await pending;
            Check(false, "A receive on a closed socket completed");
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        Console.WriteLine("Socket client: OK");
    }

    // WasmEnableThreads: the synchronous operations, and threads that use the network at the same time.
    private static void TestThreads(HttpClient client, int port, int udpPort)
    {
        var endPoint = new IPEndPoint(IPAddress.Loopback, port);
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            socket.Connect(endPoint);
            byte[] received = new byte[10];
            long start = Stopwatch.GetTimestamp();
            Check(!socket.Poll(50_000, SelectMode.SelectRead) && Stopwatch.GetElapsedTime(start) > TimeSpan.FromMilliseconds(40), "Poll without data");
            socket.ReceiveTimeout = 50;
            try
            {
                socket.Receive(received);
                Check(false, "A receive without data completed");
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut)
            {
            }
            socket.ReceiveTimeout = 0;

            Check(socket.Send([1, 2, 3]) == 3, "Send");
            var readable = new List<Socket> { socket };
            Socket.Select(readable, null, null, 10_000_000);
            Check(readable.Count == 1 && socket.Receive(received) == 3 && received[2] == 3, "Receive");
            using var stream = new NetworkStream(socket);
            stream.Write([4, 5]);
            stream.ReadExactly(received, 0, 2);
            Check(received[1] == 5, "NetworkStream");

            // A send while a receive waits on another thread.
            var receiver = new Thread(() => socket.Receive(received));
            receiver.Start();
            Thread.Sleep(20);
            socket.Send([6]);
            receiver.Join();
            Check(received[0] == 6, "The receive on another thread");
        }

        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            int length = 0;
            var server = new Thread(() =>
            {
                using TcpClient accepted = listener.AcceptTcpClient();
                byte[] buffer = new byte[10_000];
                for (int count; (count = accepted.GetStream().Read(buffer)) != 0; length += count)
                {
                }
            });
            server.Start();
            using (var sender = new TcpClient(AddressFamily.InterNetwork))
            {
                sender.Connect("localhost", ((IPEndPoint)listener.LocalEndpoint).Port);
                sender.GetStream().Write(new byte[500_000]);
            }
            server.Join();
            Check(length == 500_000, $"The server got {length} bytes");
        }

        using (var udp = new UdpClient(AddressFamily.InterNetwork))
        {
            udp.Send([7, 8], new IPEndPoint(IPAddress.Loopback, udpPort));
            IPEndPoint? sender = null;
            Check(udp.Receive(ref sender) is [7, 8] && sender!.Port == udpPort, "UdpClient.Receive");
        }
        Check(Dns.GetHostAddresses("localhost").Any(IPAddress.IsLoopback), "Dns.GetHostAddresses");
        Console.WriteLine("Synchronous sockets: OK");

        // Each thread has its own connection, and cancels a part of its receives and requests.
        var errors = new List<Exception>();
        Thread[] threads = Enumerable.Range(0, 8).Select(id => new Thread(() =>
        {
            try
            {
                Exchange(client, endPoint, id);
            }
            catch (Exception e)
            {
                lock (errors)
                {
                    errors.Add(e);
                }
            }
        })).ToArray();
        Array.ForEach(threads, thread => thread.Start());
        Array.ForEach(threads, thread => thread.Join());
        Check(errors.Count == 0, $"{errors.Count} threads failed: {errors.FirstOrDefault()}");
        Console.WriteLine("Network on several threads: OK");
    }

    private static void Exchange(HttpClient client, IPEndPoint endPoint, int id)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Connect(endPoint);
        byte[] data = new byte[20_000];
        new Random(id).NextBytes(data);
        byte[] received = new byte[data.Length];
        for (int i = 0; i < 40; i++)
        {
            using (var source = new CancellationTokenSource())
            {
                // Sometimes the data is there before the cancellation.
                Task<int> receive = socket.ReceiveAsync(received, source.Token).AsTask();
                if (i % 2 == 0)
                {
                    socket.Send([42]);
                }
                if (i % 4 < 2)
                {
                    Thread.Sleep(i % 3);
                }
                source.Cancel();
                int count = 0;
                try
                {
                    count = receive.Result;
                }
                catch (AggregateException e) when (e.InnerException is OperationCanceledException)
                {
                }
                if (i % 2 == 0 && count == 0)
                {
                    count = socket.Receive(received, 1, SocketFlags.None);
                }
                Check(count == (i % 2 == 0 ? 1 : 0), $"{count} bytes in round {i}");
            }

            Check(socket.Send(data) == data.Length, "The length of a send");
            for (int count = 0; count < data.Length;)
            {
                count += socket.Receive(received.AsSpan(count));
            }
            Check(received.AsSpan().SequenceEqual(data), "The data of a thread");

            if (i % 8 == 0)
            {
                using (var source = new CancellationTokenSource(i % 16 == 0 ? id : 1000))
                {
                    try
                    {
                        Check(client.GetStringAsync("/echo", source.Token).Result == "", "The response of a thread");
                    }
                    catch (AggregateException e) when (e.InnerException is OperationCanceledException)
                    {
                        Check(i % 16 == 0, "A request ended too late");
                    }
                }
            }
        }
    }

    private static async Task TestSocketIPv6()
    {
        using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> accept = listener.AcceptTcpClientAsync();
        using var client = new TcpClient(AddressFamily.InterNetworkV6);
        await client.ConnectAsync(IPAddress.IPv6Loopback, port);
        using TcpClient server = await accept;
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        Check(remote.Address.Equals(IPAddress.IPv6Loopback) && remote.Port == port, $"The IPv6 end point {remote}");
        Check(((IPEndPoint)client.Client.LocalEndPoint!).Equals(server.Client.RemoteEndPoint), "The IPv6 local end point");
        await client.GetStream().WriteAsync(new byte[] { 1 });
        Check(await server.GetStream().ReadAsync(new byte[1]) == 1, "The data over IPv6");
        Console.WriteLine("Socket over IPv6: OK");
    }

    // UDP sockets are wasi:sockets 0.3 too. The server is the echo server of run.mjs.
    private static async Task TestSocketDatagrams(int port)
    {
        var echo = new IPEndPoint(IPAddress.Loopback, port);
        // Something else of preview 3 is pending: the answers must not wait for a timer of the event loop then.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<TcpClient> accept = listener.AcceptTcpClientAsync();

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(echo);
        Check(echo.Equals(socket.RemoteEndPoint) && ((IPEndPoint)socket.LocalEndPoint!).Port != 0, "The end points of a connected UDP socket");
        byte[] received = new byte[100];
        const int Count = 200;
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < Count; i++)
        {
            await socket.SendAsync(new byte[] { 1, 2, 3 });
            Check(await socket.ReceiveAsync(received) == 3 && received[2] == 3, "The answer to a datagram");
        }
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        Check(elapsed < TimeSpan.FromSeconds(1.5), $"{Count} UDP round trips took {elapsed}");

        // A datagram is read as a whole: what does not fit is lost. An empty one is a datagram too.
        await socket.SendAsync(new byte[] { 4, 5, 6 });
        await socket.SendAsync(Array.Empty<byte>());
        await socket.SendAsync(new byte[] { 7 });
        Check(await socket.ReceiveAsync(received.AsMemory(0, 1)) == 1 && received[0] == 4, "The truncated datagram");
        Check(await socket.ReceiveAsync(received) == 0, "The empty datagram");
        while (socket.Available == 0)
        {
            await Task.Delay(1);
        }
        Check(socket.Available == 1 && socket.Poll(0, SelectMode.SelectRead), "The datagram that is waiting");
        Check(await socket.ReceiveAsync(received, SocketFlags.Peek) == 1 && await socket.ReceiveAsync(received) == 1 && received[0] == 7, "The peeked datagram");

        // A datagram that arrives after its receive was cancelled goes to the next one.
        using (var source = new CancellationTokenSource(50))
        {
            try
            {
                await socket.ReceiveAsync(received, source.Token);
                Check(false, "A UDP receive without a datagram completed");
            }
            catch (OperationCanceledException)
            {
            }
        }
        await socket.SendAsync(new byte[] { 8 });
        Check(await socket.ReceiveAsync(received) == 1 && received[0] == 8, "The datagram after a cancelled receive");
        socket.Ttl = 12;
        Check(socket.Ttl == 12, "The TTL of a UDP socket");

        // Not connected: each datagram has its address.
        using var client = new UdpClient(AddressFamily.InterNetwork);
        await client.SendAsync(new byte[] { 9, 10 }, echo);
        UdpReceiveResult answer = await client.ReceiveAsync();
        Check(answer.Buffer.AsSpan().SequenceEqual(new byte[] { 9, 10 }) && answer.RemoteEndPoint.Equals(echo), $"The answer from {answer.RemoteEndPoint}");

        using var receiver = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        using var sender = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        Task<UdpReceiveResult> datagram = receiver.ReceiveAsync();
        await sender.SendAsync(new byte[] { 11 }, (IPEndPoint)receiver.Client.LocalEndPoint!);
        UdpReceiveResult result = await datagram;
        Check(result.Buffer is [11] && result.RemoteEndPoint.Equals(sender.Client.LocalEndPoint), $"The datagram over IPv6 from {result.RemoteEndPoint}");

        // Closing ends a receive that waits.
        datagram = receiver.ReceiveAsync();
        receiver.Dispose();
        try
        {
            await datagram;
            Check(false, "A receive on a closed UDP socket completed");
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        Check(!accept.IsCompleted, "The pending accept");
        Console.WriteLine($"UDP sockets: OK ({elapsed.TotalMilliseconds / Count:F2} ms)");
    }

    // Binding, listening and accepting are wasi:sockets 0.3 too.
    private static async Task TestSocketServer()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endPoint = (IPEndPoint)listener.LocalEndPoint!;
        Check(endPoint.Port != 0, "The port of a bound socket");

        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Listen(10);
        try
        {
            other.Bind(endPoint);
            other.Listen(1);
            Check(false, "Two listeners on one port");
        }
        catch (SocketException e)
        {
            Check(e.SocketErrorCode == SocketError.AddressAlreadyInUse, $"{e.SocketErrorCode} for a port in use");
        }

        // A connection waits until it is accepted.
        Check(!listener.Poll(0, SelectMode.SelectRead), "A connection without a client");
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var clientEndPoint = (IPEndPoint)client.LocalEndPoint!;
        await client.ConnectAsync(endPoint);
        while (!listener.Poll(0, SelectMode.SelectRead))
        {
            await Task.Delay(1);
        }
        using Socket server = await listener.AcceptAsync();
        Check(server.Connected && server.RemoteEndPoint!.Equals(clientEndPoint), $"The accepted socket of {server.RemoteEndPoint}, not {clientEndPoint}");
        Check(server.LocalEndPoint!.Equals(endPoint), "The local end point of the accepted socket");
        Check((int)server.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)! != 0, "The inherited option");
        await server.SendAsync(new byte[] { 1 });
        Check(await client.ReceiveAsync(new byte[1].AsMemory()) == 1, "The data of the accepted socket");

        // Several clients at once.
        Task<Socket>[] accepts = [listener.AcceptAsync()];
        using var first = new TcpClient(AddressFamily.InterNetwork);
        using var second = new TcpClient(AddressFamily.InterNetwork);
        await first.ConnectAsync(endPoint);
        await second.ConnectAsync(endPoint);
        using Socket firstServer = await accepts[0];
        using Socket secondServer = await listener.AcceptAsync();

        // Closing the listener ends an accept that waits.
        Task<Socket> pending = listener.AcceptAsync();
        listener.Dispose();
        try
        {
            await pending;
            Check(false, "An accept on a closed socket completed");
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        // A connection which the listener has started to read, and never accepts, ends with the listener.
        for (int turns = 0; turns < 3; turns++)
        {
            var closing = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            closing.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            closing.Listen(1);
            closing.Poll(0, SelectMode.SelectRead);
            using var unaccepted = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await unaccepted.ConnectAsync(closing.LocalEndPoint!);
            for (int i = 0; i < turns; i++)
            {
                await Task.Delay(1);
            }
            closing.Dispose();
            try
            {
                using var limit = new CancellationTokenSource(5000);
                Check(await unaccepted.ReceiveAsync(new byte[1].AsMemory(), limit.Token) == 0, "Data from nobody");
            }
            catch (SocketException)
            {
            }
        }
        Console.WriteLine("Socket server: OK");
    }

    private static async Task TestSocketSendAndExit(int port)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, port);
        byte[] block = new byte[100_000];
        for (int i = 0; i < 40; i++)
        {
            await client.GetStream().WriteAsync(block);
        }
    }

    private sealed class StreamedContent(int parts, bool fail) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (int i = 0; i < parts; i++)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"part {i};"));
                await Task.Delay(20);
            }
            if (fail)
            {
                throw new InvalidOperationException("expected");
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
