// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using BlazorServerSmokeTest.Components;
using DotNetJs.AspNetCore;

namespace BlazorServerSmokeTest;

// Interactive server components (Blazor Server): the circuits, the SignalR hub of Blazor and its long polling transport
// run in the application, which gets its requests from Node.js (the server of the JS host, UseJSHostServer).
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

        WebApplication app = builder.Build();
        app.UseAntiforgery();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        await app.StartAsync();
        s_app = app;
        return 0;
    }
}
