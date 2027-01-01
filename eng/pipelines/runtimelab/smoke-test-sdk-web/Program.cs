// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The app of docs/using-nativeaot/aspnetcore-server.md that runs on all targets, each with the server of its host.
using DotNetJs.AspNetCore;
using Wasi.AspNetCore;

#if TEMPLATE
// The program of "dotnet new web", which names no server.
var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/", () => "Hello from ASP.NET Core");

app.Run();
#else
#if TEMPLATE_BUILDER
// As in the template of "dotnet new web". It brings all of Kestrel, also to the targets that don't use it.
WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
#else
WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = args });
#endif
if (OperatingSystem.IsWasi())
{
    builder.WebHost.UseWasiHttpServer();
}
else if (OperatingSystem.IsBrowser())
{
    builder.WebHost.UseJSHostServer();
}
else
{
    builder.WebHost.UseKestrelCore();
}
builder.Services.AddRoutingCore();

WebApplication app = builder.Build();
app.MapGet("/", () => "Hello from ASP.NET Core");

// A JavaScript host hands in requests when Main has returned.
await app.StartAsync();
if (!OperatingSystem.IsBrowser())
{
    await app.WaitForShutdownAsync();
}
#endif
