// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The keys of ASP.NET Core data protection (antiforgery tokens, circuits of Blazor Server) on a host that keeps no files.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Options;

namespace NativeAot.AspNetCore
{
    /// <summary>
    /// Uses a repository in memory that tells about it, unless the application configured one or the default folder works.
    /// </summary>
    /// <remarks>
    /// By default, the keys get lost without notice: ASP.NET Core takes the file system in the memory of a browser module for
    /// a persistent one, and without any folder it only writes to the log.
    /// </remarks>
    internal sealed class DataProtectionKeyOptions : IPostConfigureOptions<KeyManagementOptions>
    {
        public void PostConfigure(string? name, KeyManagementOptions options)
        {
            if (options.XmlRepository is null && !HasDefaultFolder())
            {
                options.XmlRepository = new InMemoryKeyRepository();
            }
        }

        private static bool HasDefaultFolder()
        {
#if TARGET_WASI
            // The folder that ASP.NET Core takes, which exists with a preopened directory.
            string? appData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            string folder = appData is not null
                ? Path.Combine(appData, "ASP.NET", "DataProtection-Keys")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aspnet", "DataProtection-Keys");
            try
            {
                Directory.CreateDirectory(folder);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
#else
            return false;
#endif
        }
    }

    internal sealed class InMemoryKeyRepository : IXmlRepository
    {
        private readonly List<XElement> _elements = new();

        public IReadOnlyCollection<XElement> GetAllElements()
        {
            lock (_elements)
            {
                return _elements.Select(static element => new XElement(element)).ToArray();
            }
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            lock (_elements)
            {
                _elements.Add(new XElement(element));
            }
            // Not to the log, which an application does not need to have.
            Console.Error.WriteLine(
                "warning: The new data protection key is only in memory. What it protects, such as antiforgery tokens, is not valid in " +
                "another instance or after a restart. Configure a place for the keys, for example with " +
                "AddDataProtection().PersistKeysToFileSystem on a directory that the host provides.");
        }
    }
}
