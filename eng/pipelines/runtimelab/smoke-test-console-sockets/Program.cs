// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

// The server and the client of each test are in this program, so it needs no other network than the one of the device
// itself. Main returns 100 if every test passes.
(string Name, Func<Task> Run)[] tests =
[
    (nameof(Blocking), () => { Blocking(); return Task.CompletedTask; }),
    (nameof(Timeouts), () => { Timeouts(); return Task.CompletedTask; }),
    (nameof(Poll), () => { Poll(); return Task.CompletedTask; }),
    (nameof(Large), Large),
    (nameof(Refused), Refused),
    (nameof(Udp), Udp),
    (nameof(Canceled), Canceled),
    (nameof(Closed), Closed),
    (nameof(Names), Names),
    (nameof(Http), Http),
    (nameof(Https), Https),
];

int failed = 0;
foreach ((string name, Func<Task> run) in tests)
{
    Stopwatch time = Stopwatch.StartNew();
    try
    {
        await run().WaitAsync(TimeSpan.FromSeconds(60));
        Console.WriteLine($"{name}: passed in {time.ElapsedMilliseconds} ms");
    }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($"{name}: FAILED {e}");
    }
}
Console.WriteLine(failed == 0 ? "All socket tests passed" : $"{failed} socket tests failed");
// eng/embedded/emulator/run.sh reads this line.
Console.WriteLine($"PackageSmoke exit {(failed == 0 ? 100 : 1)}");
return failed == 0 ? 100 : 1;

static void Check(bool condition, string what)
{
    if (!condition)
    {
        throw new InvalidOperationException(what);
    }
}

static int Start(out TcpListener listener)
{
    listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

// Calls that block, in two threads.
static void Blocking()
{
    int port = Start(out TcpListener listener);
    Exception? error = null;
    Thread server = new(() =>
    {
        try
        {
            using Socket socket = listener.AcceptSocket();
            byte[] buffer = new byte[16];
            int count = socket.Receive(buffer);
            socket.Send(buffer.AsSpan(0, count));
            socket.Shutdown(SocketShutdown.Send);
            Check(socket.Receive(buffer) == 0, "the server sees the end");
        }
        catch (Exception e)
        {
            error = e;
        }
    });
    server.Start();
    using (Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
    {
        client.NoDelay = true;
        client.Connect(IPAddress.Loopback, port);
        Check(((IPEndPoint)client.RemoteEndPoint!).Port == port, "the address of the server");
        client.Send("ping"u8);
        byte[] buffer = new byte[16];
        int count = client.Receive(buffer);
        Check(buffer.AsSpan(0, count).SequenceEqual("ping"u8), "the answer");
        Check(client.Receive(buffer) == 0, "the client sees the end");
    }
    server.Join();
    listener.Stop();
    Check(error == null, $"the server: {error}");
}

static void Timeouts()
{
    int port = Start(out TcpListener listener);
    using TcpClient client = new("127.0.0.1", port);
    client.ReceiveTimeout = 200;
    long start = Stopwatch.GetTimestamp();
    try
    {
        client.Client.Receive(new byte[1]);
        Check(false, "Receive has to end with an error");
    }
    catch (SocketException e)
    {
        Check(e.SocketErrorCode == SocketError.TimedOut, $"{e.SocketErrorCode} instead of TimedOut");
    }
    Check(Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 190, "Receive ended too soon");
    listener.Stop();
}

static void Poll()
{
    int port = Start(out TcpListener listener);
    Check(!listener.Pending(), "no connection yet");
    using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    client.Connect(IPAddress.Loopback, port);
    Check(listener.Server.Poll(5_000_000, SelectMode.SelectRead), "a connection waits");
    using Socket server = listener.AcceptSocket();
    Check(client.Poll(0, SelectMode.SelectWrite) && !client.Poll(0, SelectMode.SelectRead), "only ready to send");
    server.Send("12345"u8);
    List<Socket> readable = [client, server];
    Socket.Select(readable, null, null, 5_000_000);
    Check(readable.Count == 1 && readable[0] == client, "Select finds the client");
    Check(client.Available == 5, $"{client.Available} bytes available");
    listener.Stop();
}

// More than the buffers of the system hold, in both directions at once, over several connections.
static async Task Large()
{
    const int Connections = 4, Size = 300_000;
    int port = Start(out TcpListener listener);
    Task[] tasks = new Task[Connections * 2];
    for (int i = 0; i < Connections; i++)
    {
        TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, port);
        TcpClient server = await listener.AcceptTcpClientAsync();
        tasks[i * 2] = Exchange(client, (byte)i, (byte)(i + 100));
        tasks[i * 2 + 1] = Exchange(server, (byte)(i + 100), (byte)i);
    }
    await Task.WhenAll(tasks);
    listener.Stop();

    static async Task Exchange(TcpClient connection, byte send, byte receive)
    {
        using (connection)
        {
            NetworkStream stream = connection.GetStream();
            byte[] data = new byte[Size];
            Array.Fill(data, send);
            Task sending = Task.Run(async () =>
            {
                await stream.WriteAsync(data);
                connection.Client.Shutdown(SocketShutdown.Send);
            });
            byte[] buffer = new byte[4096];
            int total = 0, count;
            while ((count = await stream.ReadAsync(buffer)) != 0)
            {
                Check(buffer.AsSpan(0, count).IndexOfAnyExcept(receive) < 0, "the data");
                total += count;
            }
            Check(total == Size, $"{total} bytes instead of {Size}");
            await sending;
        }
    }
}

static async Task Refused()
{
    int port = Start(out TcpListener listener);
    listener.Stop();
    try
    {
        using TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, port);
        Check(false, "the connection has to fail");
    }
    catch (SocketException e)
    {
        Check(e.SocketErrorCode == SocketError.ConnectionRefused, $"{e.SocketErrorCode} instead of ConnectionRefused");
    }
}

static async Task Udp()
{
    using UdpClient server = new(new IPEndPoint(IPAddress.Loopback, 0));
    using UdpClient client = new();
    IPEndPoint address = (IPEndPoint)server.Client.LocalEndPoint!;
    Task<UdpReceiveResult> receive = server.ReceiveAsync();
    await client.SendAsync("one"u8.ToArray(), address);
    UdpReceiveResult result = await receive;
    Check(result.Buffer.AsSpan().SequenceEqual("one"u8), "the first datagram");
    server.Send("two"u8, result.RemoteEndPoint);
    IPEndPoint? from = null;
    Check(client.Receive(ref from).AsSpan().SequenceEqual("two"u8) && from.Equals(address), "the second datagram");
}

static async Task Canceled()
{
    int port = Start(out TcpListener listener);
    using TcpClient client = new("127.0.0.1", port);
    using CancellationTokenSource source = new(100);
    try
    {
        _ = await client.GetStream().ReadAsync(new byte[1], source.Token);
        Check(false, "the read has to be canceled");
    }
    catch (OperationCanceledException)
    {
    }
    listener.Stop();
}

static async Task Closed()
{
    Start(out TcpListener listener);
    Task<Socket> accept = listener.AcceptSocketAsync();
    await Task.Delay(50);
    listener.Stop();
    try
    {
        await accept;
        Check(false, "the accept has to fail");
    }
    catch (SocketException e)
    {
        Check(e.SocketErrorCode == SocketError.OperationAborted, $"{e.SocketErrorCode} instead of OperationAborted");
    }
}

static async Task Names()
{
    Check(Dns.GetHostName().Length > 0, "the name of the device");
    IPAddress[] addresses = await Dns.GetHostAddressesAsync("localhost");
    Check(addresses is [var address] && address.Equals(IPAddress.Loopback), "localhost");
    try
    {
        Dns.GetHostAddresses("no-such-name.invalid");
        Check(false, "the name has to be unknown");
    }
    catch (SocketException)
    {
    }
}

static async Task Http()
{
    int port = Start(out TcpListener listener);
    Task server = Task.Run(async () =>
    {
        using TcpClient connection = await listener.AcceptTcpClientAsync();
        NetworkStream stream = connection.GetStream();
        StreamReader reader = new(stream, Encoding.ASCII);
        // Two requests over one connection, the second with a body.
        for (int i = 0; i < 2; i++)
        {
            string request = (await reader.ReadLineAsync())!;
            int length = 0;
            while (await reader.ReadLineAsync() is { Length: > 0 } header)
            {
                if (header.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase))
                {
                    length = int.Parse(header.AsSpan(16));
                }
            }
            char[] body = new char[length];
            if (length > 0)
            {
                await reader.ReadBlockAsync(body);
            }
            byte[] answer = Encoding.ASCII.GetBytes($"{request} {new string(body)}");
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {answer.Length}\r\n\r\n"));
            await stream.WriteAsync(answer);
        }
    });
    using HttpClient client = new();
    string text = await client.GetStringAsync($"http://localhost:{port}/first");
    Check(text == "GET /first HTTP/1.1 ", text);
    using HttpResponseMessage response = await client.PostAsync($"http://localhost:{port}/second", new StringContent("hello"));
    text = await response.Content.ReadAsStringAsync();
    Check(text == "POST /second HTTP/1.1 hello", text);
    await server;
    listener.Stop();
}

// There is no TLS yet, and the error has to say so.
static async Task Https()
{
    int port = Start(out TcpListener listener);
    using HttpClient client = new();
    try
    {
        await client.GetStringAsync($"https://127.0.0.1:{port}/");
        Check(false, "https has to fail");
    }
    catch (HttpRequestException e)
    {
        Check(e.ToString().Contains("TLS (https) is not supported on this platform yet"), e.ToString());
    }
    listener.Stop();
}
