// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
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
        // TODO-LLVM: replaces the antiforgery service, whose data protection needs AES, which WASI and the browser build lack;
        // remove once they support it. See issue #537.
        builder.Services.AddSingleton<IAntiforgery, NoAntiforgery>();
        builder.Services.AddRouting();
        builder.Services.AddRazorComponents();

        WebApplication app = builder.Build();
        app.MapRazorComponents<App>().DisableAntiforgery();
        await app.StartAsync();
        Console.WriteLine("started");

        InProcessServer server = app.Services.GetRequiredService<InProcessServer>();
        (int status, string body) hello = await server.GetAsync("/hello/world");
        Console.WriteLine($"{hello.status} {hello.body}");
        (int status, string body) slow = await server.GetAsync("/slow");
        Console.WriteLine($"{slow.status} {slow.body}");
        (int status, string body) missing = await server.GetAsync("/missing");
        Console.WriteLine($"{missing.status} {missing.body}");
        await app.StopAsync();

        bool ok = hello.status == 200
            && hello.body.Contains("<nav>layout nav</nav>")
            && hello.body.Contains("<h1>Hello, world</h1>")
            && hello.body.Contains("<li>alpha &amp; escaped &lt;5&gt;</li>")
            && hello.body.Contains("<li>gamma &lt;b&gt; &amp; escaped &lt;9&gt;</li>")
            && slow.status == 200 && slow.body.Contains("Delay finished")
            && slow.body.Contains("Loading...")
            && missing.status == 404;

        Console.WriteLine(ok ? "PASSED" : "FAILED");
        return ok ? 100 : 1;
    }
}

#endif

// The pages have no form, so no token is ever needed.
internal sealed class NoAntiforgery : IAntiforgery
{
    private static readonly AntiforgeryTokenSet s_tokens = new("", "", "form", "header");

    public AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) => s_tokens;

    public AntiforgeryTokenSet GetTokens(HttpContext httpContext) => s_tokens;

    public Task<bool> IsRequestValidAsync(HttpContext httpContext) => Task.FromResult(true);

    public Task ValidateRequestAsync(HttpContext httpContext) => Task.CompletedTask;

    public void SetCookieTokenAndHeader(HttpContext httpContext) { }
}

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
        MemoryStream body = new();
        HttpResponseFeature response = new() { Body = body };
        FeatureCollection features = new();
        features.Set<IHttpRequestFeature>(new HttpRequestFeature { Method = "GET", Scheme = "http", Path = path, PathBase = "", Protocol = "HTTP/1.1", Headers = new HeaderDictionary { ["Host"] = "localhost" } });
        features.Set<IHttpResponseFeature>(response);
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(body));

        await _handler!(features);
        return (response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }
}
#endif
