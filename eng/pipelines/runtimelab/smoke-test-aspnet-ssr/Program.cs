// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using AspNetSsrSmokeTest.Components;

namespace AspNetSsrSmokeTest;

#if !JS_HOST && !WASI_HOST
// A WebApplication with MapRazorComponents on a server that does not listen: the host hands each request in
// and reads the response, like the fetch handler of a Worker would.
internal static class Program
{
    private static async Task<int> Main()
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddSingleton<InProcessServer>();
        builder.Services.AddSingleton<IServer>(sp => sp.GetRequiredService<InProcessServer>());
        // The keys for the antiforgery tokens stay in memory: the application answers all requests itself, and ends.
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddRouting();
        builder.Services.AddRazorComponents();

        WebApplication app = builder.Build();
        app.UseAntiforgery();
        app.MapRazorComponents<App>();
        await app.StartAsync();
        Console.WriteLine("started");

        InProcessServer server = app.Services.GetRequiredService<InProcessServer>();
        (int status, string body) hello = await server.GetAsync("/hello/world");
        Console.WriteLine($"{hello.status} {hello.body}");
        (int status, string body) slow = await server.GetAsync("/slow");
        Console.WriteLine($"{slow.status} {slow.body}");
        (int status, string body) missing = await server.GetAsync("/missing");
        Console.WriteLine($"{missing.status} {missing.body}");
        bool formOk = await CheckFormAsync(server);
        await app.StopAsync();

        bool ok = hello.status == 200
            && hello.body.Contains("<nav>layout nav</nav>")
            && hello.body.Contains("<h1>Hello, world</h1>")
            && hello.body.Contains("<li>alpha &amp; escaped &lt;5&gt;</li>")
            && hello.body.Contains("<li>gamma &lt;b&gt; &amp; escaped &lt;9&gt;</li>")
            && slow.status == 200 && slow.body.Contains("Delay finished")
            && slow.body.Contains("Loading...")
            && missing.status == 404
            && formOk;

        Console.WriteLine(ok ? "PASSED" : "FAILED");
        return ok ? 100 : 1;
    }

    // A form is accepted with the antiforgery token of its page, and refused without it, with a changed one, or without the
    // cookie that belongs to it.
    private static async Task<bool> CheckFormAsync(InProcessServer server)
    {
        (int status, string body, string cookie) page = await server.SendAsync("GET", "/form");
        string token = Regex.Match(page.body, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        // Not the last character, which has unused bits.
        char changed = token.Length > 40 && token[40] == 'A' ? 'B' : 'A';
        string changedToken = token.Length > 40 ? token[..40] + changed + token[41..] : "";

        async Task<bool> Post(string token, string cookie, int expectedStatus)
        {
            string form = $"_handler=message&text=some+text&__RequestVerificationToken={Uri.EscapeDataString(token)}";
            (int status, string body, _) = await server.SendAsync("POST", "/form", form, cookie);
            Console.WriteLine($"/form: {status}");
            return status == expectedStatus && body.Contains("<h1>Got some text</h1>") == (expectedStatus == 200);
        }

        return page.status == 200 && token != "" && page.cookie != ""
            && await Post(token, page.cookie, 200)
            && await Post(changedToken, page.cookie, 400)
            && await Post("", page.cookie, 400)
            && await Post(token, "", 400);
    }
}

#endif

#if !JS_HOST && !WASI_HOST
internal sealed class InProcessServer : IServer
{
    private Func<IFeatureCollection, Task>? _handler;

    public IFeatureCollection Features { get; } = new FeatureCollection();

    public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull
    {
        _handler = async features =>
        {
            TContext context = application.CreateContext(features);
            try
            {
                await application.ProcessRequestAsync(context);
                application.DisposeContext(context, null);
            }
            catch (Exception ex)
            {
                application.DisposeContext(context, ex);
                throw;
            }
        };
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() { }

    public async Task<(int Status, string Body)> GetAsync(string path)
    {
        (int status, string body, _) = await SendAsync("GET", path);
        return (status, body);
    }

    // Returns the first cookie of the response too, as "name=value".
    public async Task<(int Status, string Body, string Cookie)> SendAsync(string method, string path, string form = "", string cookie = "")
    {
        MemoryStream body = new();
        HttpResponseFeature response = new() { Body = body };
        IHeaderDictionary headers = new HeaderDictionary { ["Host"] = "localhost" };
        byte[] content = Encoding.UTF8.GetBytes(form);
        if (content.Length != 0)
        {
            headers.ContentType = "application/x-www-form-urlencoded";
            headers.ContentLength = content.Length;
        }
        if (cookie != "")
        {
            headers.Cookie = cookie;
        }
        FeatureCollection features = new();
        features.Set<IHttpRequestFeature>(new HttpRequestFeature { Method = method, Scheme = "http", Path = path, PathBase = "", Protocol = "HTTP/1.1", Headers = headers, Body = new MemoryStream(content) });
        features.Set<IHttpResponseFeature>(response);
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(body));

        await _handler!(features);
        return (response.StatusCode, Encoding.UTF8.GetString(body.ToArray()), response.Headers.SetCookie.ToString().Split(';')[0]);
    }
}
#endif
