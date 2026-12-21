// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The server project of a Blazor Web App, as the template has it, on the .NET of the host: it prerenders the
// components of the client, and serves the client, which is compiled by NativeAOT-LLVM.

using BlazorWebAppClient;
using BlazorWebAppServer.Components;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveWebAssemblyComponents();

var app = builder.Build();

app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveWebAssemblyRenderMode()
    .AddAdditionalAssemblies(typeof(Counter).Assembly);

// The test reads the address from the output.
app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine($"LISTENING {app.Urls.First()}"));

app.Run();
