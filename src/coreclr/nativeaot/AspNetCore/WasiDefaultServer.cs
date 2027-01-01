// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Makes an application that names no server for WASI work as it is, such as the one of "dotnet new web". Its builder
// registers Kestrel, which needs sockets that listen and threads, so the server of the WASI host takes its place.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Wasi.AspNetCore
{
    /// <summary>Gives each host that the application builds the server, unless it has one of its own.</summary>
    internal sealed class WasiDefaultServer : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        // The event that tools use to change a host, such as WebApplicationFactory. It comes after the code of the application
        // has registered its services.
        private const string HostingListener = "Microsoft.Extensions.Hosting";
        private const string HostBuildingEvent = "HostBuilding";

        public static void Register() => DiagnosticListener.AllListeners.Subscribe(new WasiDefaultServer());

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == HostingListener)
            {
                listener.Subscribe(this, static name => name == HostBuildingEvent);
            }
        }

        public void OnNext(KeyValuePair<string, object?> hostingEvent)
        {
            if (hostingEvent.Key == HostBuildingEvent && hostingEvent.Value is IHostBuilder builder)
            {
                builder.ConfigureServices(static services =>
                {
                    // The last one is the one that the host uses.
                    ServiceDescriptor? server = services.LastOrDefault(static service => service.ServiceType == typeof(IServer) && !service.IsKeyedService);
                    if (server is null || IsKestrel(server))
                    {
                        WasiHttpServer.AddTo(services);
                    }
                });
            }
        }

        // The class is internal.
        private static bool IsKestrel(ServiceDescriptor server)
            => server.ImplementationType?.FullName == "Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerImpl";

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
