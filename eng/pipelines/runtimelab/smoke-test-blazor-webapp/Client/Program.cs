// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The client project of a Blazor Web App, as the template has it: the components that the server prerenders
// are made interactive here. "run-in-browser.mjs" drives the server and the page.

using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

await builder.Build().RunAsync();
