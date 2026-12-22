// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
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
