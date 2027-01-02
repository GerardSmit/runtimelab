// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

// Main returns 100 if every test passes.
Dictionary<string, int> ports = ReadResource("ports").Split('\n', StringSplitOptions.RemoveEmptyEntries)
    .Select(line => line.Split(' ')).ToDictionary(parts => parts[0], parts => int.Parse(parts[1]));
X509Certificate2Collection roots = new();
roots.ImportFromPem(ReadResource("root"));

(string Name, Func<Task> Run)[] tests =
[
    ("Certificate", () => { ReadCertificate(); return Task.CompletedTask; }),
    ("Tls13", () => Good("tls13", "hello TLSv1.3")),
    ("Tls12", () => Good("tls12", "hello TLSv1.2")),
    ("Ecdsa", () => Good("ecdsa", "hello TLSv1.3")),
    ("Large", Large),
    ("Stream", Stream),
    ("Parallel", () => Task.WhenAll(Good("tls13", "hello TLSv1.3"), Good("tls12", "hello TLSv1.2"))),
    ("Callback", Callback),
    ("WrongName", () => Bad("name", "RemoteCertificateNameMismatch")),
    ("Expired", () => Bad("expired", "Check its clock")),
    ("NotYetValid", () => Bad("future", "Check its clock")),
    ("UnknownRoot", () => Bad("unknown", "PartialChain")),
    ("ForgedRoot", () => Bad("forged", "PartialChain")),
    ("WrongUsage", () => Bad("usage", "NotValidForUsage")),
    ("NoRoots", NoRoots),
];

int failed = 0;
foreach ((string name, Func<Task> run) in tests)
{
    Stopwatch time = Stopwatch.StartNew();
    try
    {
        await run().WaitAsync(TimeSpan.FromSeconds(100));
        Console.WriteLine($"{name}: passed in {time.ElapsedMilliseconds} ms");
    }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($"{name}: FAILED {e}");
    }
}
Console.WriteLine(failed == 0 ? "All https tests passed" : $"{failed} https tests failed");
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

static string ReadResource(string name)
{
    using StreamReader reader = new(typeof(Program).Assembly.GetManifestResourceStream(name)!);
    return reader.ReadToEnd();
}

X509ChainPolicy Trust()
{
    X509ChainPolicy policy = new() { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
    policy.CustomTrustStore.AddRange(roots);
    return policy;
}

HttpClient CreateClient(X509ChainPolicy? policy) =>
    new(new SocketsHttpHandler { SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy } });

void ReadCertificate()
{
    X509Certificate2 root = roots[0];
    Check(root.Subject == "CN=Test root" && root.Issuer == root.Subject, root.Subject);
    Check(root.NotBefore.ToUniversalTime() == new DateTime(2020, 1, 1), root.NotBefore.ToString());
    Check(root.Thumbprint.Length == 40, root.Thumbprint);
}

// Two requests over one connection, the second with a body.
async Task Good(string server, string expected)
{
    using HttpClient client = CreateClient(Trust());
    string text = await client.GetStringAsync($"https://localhost:{ports[server]}/");
    Check(text == expected, text);
    using HttpResponseMessage response = await client.PostAsync($"https://localhost:{ports[server]}/", new StringContent("abc"));
    text = await response.Content.ReadAsStringAsync();
    Check(text == "cba", text);
}

async Task Large()
{
    using HttpClient client = CreateClient(Trust());
    foreach (string server in (string[])["tls13", "tls12"])
    {
        byte[] data = await client.GetByteArrayAsync($"https://localhost:{ports[server]}/large");
        Check(data.Length == 200000 && data.AsSpan().IndexOfAnyExcept((byte)'x') < 0, $"{data.Length} bytes");
        string text = new('a', 50000);
        using HttpResponseMessage response = await client.PostAsync($"https://localhost:{ports[server]}/", new StringContent(text + "b"));
        Check(await response.Content.ReadAsStringAsync() == "b" + text, "a large request");
    }
}

// SslStream with calls that block, small reads and a check of the connection.
Task Stream()
{
    using TcpClient connection = new("127.0.0.1", ports["tls13"]);
    using SslStream stream = new(connection.GetStream());
    stream.AuthenticateAsClient(new SslClientAuthenticationOptions
    {
        // The certificate has this address as well.
        TargetHost = "127.0.0.1",
        CertificateChainPolicy = Trust(),
    });
    Check(stream.SslProtocol == SslProtocols.Tls13 && stream.IsEncrypted && stream.IsAuthenticated, stream.SslProtocol.ToString());
    Check(stream.NegotiatedCipherSuite.ToString().StartsWith("TLS_"), stream.NegotiatedCipherSuite.ToString());
    Check(stream.RemoteCertificate!.Subject == "CN=Test good", stream.RemoteCertificate.Subject);
    stream.Write("GET / HTTP/1.1\r\nConnection: close\r\n\r\n"u8);
    StringBuilder text = new();
    byte[] buffer = new byte[3];
    while (stream.Read(buffer) is > 0 and int count)
    {
        text.Append(Encoding.ASCII.GetString(buffer, 0, count));
    }
    Check(text.ToString().EndsWith("hello TLSv1.3"), text.ToString());
    return Task.CompletedTask;
}

// The callback sees the certificates and the errors, and decides.
async Task Callback()
{
    foreach (bool accept in (bool[])[true, false])
    {
        string seen = "";
        using TcpClient connection = new("127.0.0.1", ports["name"]);
        using SslStream stream = new(connection.GetStream(), false, (_, certificate, chain, errors) =>
        {
            seen = $"{certificate!.Subject} {chain!.ChainElements.Count} {errors}";
            return accept;
        });
        bool accepted = true;
        try
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", CertificateChainPolicy = Trust() });
        }
        catch (AuthenticationException)
        {
            accepted = false;
        }
        Check(seen == "CN=Test name 3 RemoteCertificateNameMismatch" && accepted == accept, $"{seen} {accepted}");
    }
}

async Task Bad(string server, string message)
{
    using HttpClient client = CreateClient(Trust());
    await Fails(client, server, message);
}

// Without a list of trusted certificates, none is good.
async Task NoRoots()
{
    using HttpClient client = new();
    await Fails(client, "tls13", "PartialChain");
}

async Task Fails(HttpClient client, string server, string message)
{
    try
    {
        await client.GetStringAsync($"https://localhost:{ports[server]}/");
    }
    catch (HttpRequestException e) when (e.InnerException is AuthenticationException inner)
    {
        Check(inner.Message.Contains(message), inner.Message);
        return;
    }
    Check(false, "the connection has to fail");
}
