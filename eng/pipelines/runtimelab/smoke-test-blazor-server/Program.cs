// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using BlazorServerSmokeTest.Components;
using DotNetJs.AspNetCore;

namespace BlazorServerSmokeTest;

// Interactive server components (Blazor Server): the circuits, the SignalR hub of Blazor and its long polling transport
// run in the application, which gets its requests from Node.js (the server of the JS host, DotNetJsAspNetCoreServer).
// "run-in-browser.mjs" serves it and clicks a button of a page in a headless Chrome.
internal static partial class Program
{
    private static WebApplication? s_app;

    private static async Task<int> Main()
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseJSHostServer();
        builder.Services.AddRouting();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        // TODO-LLVM: replaces the antiforgery service and the data protection of the circuit ids and component markers, which
        // need AES, which WASI and the browser build lack; remove once they support it. See issue #537.
        builder.Services.AddSingleton<IAntiforgery, NoAntiforgery>();
        builder.Services.Replace(ServiceDescriptor.Singleton<IDataProtectionProvider, UnprotectedDataProtectionProvider>());

        WebApplication app = builder.Build();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode().DisableAntiforgery();
        await app.StartAsync();
        s_app = app;
        return 0;
    }
}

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

// Leaves the data as it is: not safe outside of this test, where the client is the test itself.
internal sealed class UnprotectedDataProtectionProvider : IDataProtectionProvider, IDataProtector
{
    public IDataProtector CreateProtector(string purpose) => this;

    public byte[] Protect(byte[] plaintext) => plaintext;

    public byte[] Unprotect(byte[] protectedData) => protectedData;
}
