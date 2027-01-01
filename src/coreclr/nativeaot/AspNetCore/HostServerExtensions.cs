// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The public API of the package, the same for all hosts: a project compiles against the build without a host, and gets
// the one of its runtime identifier.

using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
#if TARGET_BROWSER || TARGET_WASI
using NativeAot.AspNetCore;
#endif

namespace DotNetJs.AspNetCore
{
    /// <summary>Adds the ASP.NET Core server of applications that run in a JavaScript host.</summary>
    public static class JSHostServerExtensions
    {
        /// <summary>
        /// Serves the application to the requests of its JavaScript host, such as Node.js or Cloudflare Workers, which
        /// <c>dotnet.aspnetcore.js</c> hands in. An application with Kestrel or without a server gets this one by itself.
        /// </summary>
        /// <param name="builder">The web host builder of the application.</param>
        /// <returns>The same builder.</returns>
        /// <exception cref="PlatformNotSupportedException">The application was not built for <c>browser-wasm</c>.</exception>
        public static IWebHostBuilder UseJSHostServer(this IWebHostBuilder builder)
        {
            ArgumentNullException.ThrowIfNull(builder);
#if TARGET_BROWSER
            return builder.ConfigureServices(JSHostServer.AddTo);
#else
            throw new PlatformNotSupportedException("UseJSHostServer needs an application for browser-wasm.");
#endif
        }

        /// <summary>
        /// Runs the entry point of the application, with the default server, until it ends or has started the server. The build adds
        /// the call to the application; it is not meant to be called by hand.
        /// </summary>
        /// <param name="entryPoint">Runs the entry point and returns its exit code.</param>
        /// <returns>The exit code, or zero when the entry point goes on.</returns>
        /// <exception cref="PlatformNotSupportedException">The application was not built for <c>browser-wasm</c>.</exception>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Task<int> RunEntryPoint(Func<Task<int>> entryPoint)
        {
            ArgumentNullException.ThrowIfNull(entryPoint);
#if TARGET_BROWSER
            HostDefaultServer.Register();
            return HostEntryPoint.RunAsync(entryPoint);
#else
            throw new PlatformNotSupportedException("RunEntryPoint needs an application for browser-wasm.");
#endif
        }
    }
}

namespace Wasi.AspNetCore
{
    /// <summary>Adds the ASP.NET Core server of applications that run in a WASI host.</summary>
    public static class WasiHttpServerExtensions
    {
        /// <summary>
        /// Serves the application to the requests of its WASI host, such as <c>wasmtime serve</c>, which calls the
        /// <c>wasi:http/incoming-handler</c> interface that the component exports with <c>WasiAspNetCoreServer</c>. An
        /// application with Kestrel or without a server gets this one by itself.
        /// </summary>
        /// <param name="builder">The web host builder of the application.</param>
        /// <returns>The same builder.</returns>
        /// <exception cref="PlatformNotSupportedException">The application was not built for <c>wasi-wasm</c>.</exception>
        public static IWebHostBuilder UseWasiHttpServer(this IWebHostBuilder builder)
        {
            ArgumentNullException.ThrowIfNull(builder);
#if TARGET_WASI
            return builder.ConfigureServices(WasiHttpServer.AddTo);
#else
            throw new PlatformNotSupportedException("UseWasiHttpServer needs an application for wasi-wasm.");
#endif
        }

        /// <summary>
        /// Sets the entry point of the application, which the first request runs, and the default server. The build adds the call to the
        /// application; it is not meant to be called by hand.
        /// </summary>
        /// <param name="entryPoint">Runs the entry point and returns its exit code.</param>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static void SetEntryPoint(Func<Task<int>> entryPoint)
        {
            ArgumentNullException.ThrowIfNull(entryPoint);
#if TARGET_WASI
            WasiHttpServer.EntryPoint = entryPoint;
            HostDefaultServer.Register();
#endif
        }
    }
}
