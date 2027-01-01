// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The methods with which an application, and "WebApplication.CreateBuilder", add Kestrel to a host. In an application for a
// WebAssembly host, they do nothing, and the server of this package serves the requests. Without the original methods,
// nothing uses the code of Kestrel, so the compiler leaves it out.

using System;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Microsoft.AspNetCore.Hosting
{
    public static class WebHostBuilderKestrelExtensions
    {
        public static IWebHostBuilder UseKestrelHttpsConfiguration(this IWebHostBuilder hostBuilder) => hostBuilder;

        public static IWebHostBuilder UseKestrel(this IWebHostBuilder hostBuilder) => hostBuilder;

        public static IWebHostBuilder UseKestrelCore(this IWebHostBuilder hostBuilder) => hostBuilder;

        public static IWebHostBuilder UseKestrel(this IWebHostBuilder hostBuilder, Action<KestrelServerOptions> options) => hostBuilder;

        public static IWebHostBuilder ConfigureKestrel(this IWebHostBuilder hostBuilder, Action<KestrelServerOptions> options) => hostBuilder;

        public static IWebHostBuilder UseKestrel(this IWebHostBuilder hostBuilder, Action<WebHostBuilderContext, KestrelServerOptions> configureOptions) => hostBuilder;

        public static IWebHostBuilder ConfigureKestrel(this IWebHostBuilder hostBuilder, Action<WebHostBuilderContext, KestrelServerOptions> configureOptions) => hostBuilder;
    }
}
