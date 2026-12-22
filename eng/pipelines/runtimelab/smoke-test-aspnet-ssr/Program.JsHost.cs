// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if JS_HOST || WASI_HOST
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using AspNetSsrSmokeTest.Components;
#if JS_HOST
using DotNetJs.AspNetCore;
#else
using Wasi.AspNetCore;
#endif

namespace AspNetSsrSmokeTest;

// The same application on the server of the JS host (UseJSHostServer): Main starts it, and the JS side hands
// it the requests of Node.js ("run-in-node.mjs") or of a Worker ("workers-entry.mjs", run by "run-in-workerd.mjs"),
// which also check the responses. With WasiAspNetCoreServer, the host is "wasmtime serve" ("run-in-wasmtime.mjs").
internal static partial class Program
{
    private static WebApplication? s_app;

    private static async Task<int> Main()
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
#if JS_HOST
        builder.WebHost.UseJSHostServer();
#else
        builder.WebHost.UseWasiHttpServer();
#endif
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
#if JS_HOST
        await app.StartAsync();
        s_app = app;
#else
        // Answers each part of the request body as it arrives.
        app.MapPost("/api/upload", async context =>
        {
            byte[] buffer = new byte[64 * 1024];
            long total = 0;
            int count;
            while ((count = await context.Request.Body.ReadAsync(buffer)) != 0)
            {
                total += count;
                await context.Response.WriteAsync($"{total}\n");
            }
            await context.Response.WriteAsync("end");
        });
        app.MapPost("/api/copy", context => context.Request.Body.CopyToAsync(context.Response.Body));
        app.MapMethods("/api/head", ["HEAD"], context =>
        {
            context.Response.ContentLength = 1234;
            return Task.CompletedTask;
        });
        // Waits for a second request in the same instance.
        int requests = 0;
        TaskCompletionSource together = new();
        app.MapGet("/api/together", async context =>
        {
            int number = ++requests;
            if (number == 2)
            {
                together.SetResult();
            }
            bool isAlone = await Task.WhenAny(together.Task, Task.Delay(10_000)) != together.Task;
            await context.Response.WriteAsync(isAlone ? "alone" : $"request {number}");
            await Task.Delay(20);
            await context.Response.WriteAsync(isAlone ? "" : $" of {requests}");
        });
        app.MapGet("/api/sync", context =>
        {
            context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>()!.AllowSynchronousIO = true;
            context.Response.Body.Write("written "u8);
            context.Response.Body.Write("synchronously"u8);
            return Task.CompletedTask;
        });
        app.MapGet("/api/fail-late", async context =>
        {
            await context.Response.WriteAsync("started");
            throw new InvalidOperationException("The endpoint failed after its response had started");
        });
        s_app = app;
        switch (Environment.GetEnvironmentVariable("ASPNETCORE_TEST_MAIN"))
        {
            case "run":
                // Blocks, as in the templates, also in the part of an async Main after an await.
                await Task.Yield();
                app.Run();
                break;
            case "catch":
                // The error handling that many applications have around it.
                try
                {
                    app.Run();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Main caught {ex.GetType().Name}");
                    return 1;
                }
                finally
                {
                    Console.Error.WriteLine("Main ran its finally block");
                }
                break;
            case "wait":
                // Blocks for something else than the host.
                await app.StartAsync();
                Task.Delay(200).Wait();
                break;
            default:
                await app.RunAsync();
                break;
        }
#endif
        return 0;
    }
}
#endif
