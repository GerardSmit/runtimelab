// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if JS_HOST
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using AspNetSsrSmokeTest.Components;
using DotNetJs.AspNetCore;

namespace AspNetSsrSmokeTest;

// The same application on the server of the JS host (DotNetJsAspNetCoreServer): Main starts it, and the JS side hands
// it the requests of Node.js ("run-in-node.mjs") or of a Worker ("workers-entry.mjs", run by "run-in-workerd.mjs"),
// which also check the responses.
internal static partial class Program
{
    private static WebApplication? s_app;

    private static async Task<int> Main()
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseJSHostServer();
        // TODO-LLVM: replaces the antiforgery service, whose data protection needs AES, which WASI and the browser build lack;
        // remove once they support it. See issue #537.
        builder.Services.AddSingleton<IAntiforgery, NoAntiforgery>();
        builder.Services.AddRouting();
        builder.Services.AddRazorComponents();

        WebApplication app = builder.Build();
        app.MapRazorComponents<App>().DisableAntiforgery();
        // Minimal API endpoints: a request body, and a response flushed in chunks.
        app.MapGet("/api/hello", context => context.Response.WriteAsync("Hello from a minimal API"));
        app.MapPost("/api/echo", async context =>
        {
            using StreamReader reader = new(context.Request.Body);
            string text = await reader.ReadToEndAsync();
            context.Response.Headers["X-Echo-Length"] = text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await context.Response.WriteAsync($"{context.Request.Method} {context.Request.ContentType} {text.ToUpperInvariant()}");
        });
        app.MapGet("/api/chunks", async context =>
        {
            context.Response.ContentType = "text/plain";
            for (int i = 0; i < 3; i++)
            {
                await context.Response.WriteAsync($"chunk {i}\n");
                await context.Response.Body.FlushAsync();
                await Task.Delay(20);
            }
        });
        app.MapGet("/api/fail", context => throw new InvalidOperationException("The endpoint failed"));
        await app.StartAsync();
        s_app = app;
        return 0;
    }
}
#endif
