// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Microsoft.Extensions.Configuration
{
    /// <summary>Adds configuration which the WASI host passes to the application.</summary>
    public static class WasiConfigurationExtensions
    {
        /// <summary>
        /// Adds the values that the host passes through <c>wasi:config/store</c>. A <c>__</c> in a key separates
        /// configuration sections, as in the environment variable provider.
        /// </summary>
        /// <param name="builder">The builder to add to.</param>
        /// <returns>The builder.</returns>
        /// <remarks>Building the configuration throws <see cref="PlatformNotSupportedException"/> outside WASI.</remarks>
        public static IConfigurationBuilder AddWasiConfig(this IConfigurationBuilder builder) =>
            builder.Add(new WasiConfigurationSource());
    }

    /// <summary>The source of the <c>wasi:config/store</c> configuration provider.</summary>
    public sealed class WasiConfigurationSource : IConfigurationSource
    {
        /// <inheritdoc />
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new WasiConfigurationProvider();
    }

    /// <summary>Provides the values of <c>wasi:config/store</c>.</summary>
    public sealed unsafe class WasiConfigurationProvider : ConfigurationProvider
    {
        private const string Store = "wasi:config/store@0.2.0-rc.1";

        // The results are lowered into the return area as 32-bit words, and the host allocates their strings and lists.
        [DllImport(Store, EntryPoint = "get"), WasmImportLinkage]
        private static extern void Get(byte* key, int keyLength, int* result);

        [DllImport(Store, EntryPoint = "get-all"), WasmImportLinkage]
        private static extern void GetAll(int* result);

        /// <inheritdoc />
        public override void Load()
        {
            // The imports only exist on WASI. The check also removes them from applications for other platforms.
            if (!OperatingSystem.IsWasi())
            {
                throw new PlatformNotSupportedException();
            }

            // result<list<tuple<string, string>>, error>
            int* result = stackalloc int[4];
            GetAll(result);
            if (*(byte*)result != 0)
            {
                throw Error(result);
            }

            var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            int* entries = (int*)result[1];
            for (int i = 0; i < result[2]; i++)
            {
                int* entry = entries + i * 4;
                string key = Take(entry[0], entry[1]);
                data[key.Replace("__", ConfigurationPath.KeyDelimiter)] = Take(entry[2], entry[3]);
            }

            if (result[2] != 0)
            {
                NativeMemory.Free(entries);
            }

            Data = data;
        }

        /// <inheritdoc />
        /// <remarks>A key which was not there when the values were loaded is asked for again.</remarks>
        public override bool TryGet(string key, out string? value)
        {
            if (!OperatingSystem.IsWasi())
            {
                throw new PlatformNotSupportedException();
            }

            if (base.TryGet(key, out value))
            {
                return true;
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(key.Replace(ConfigurationPath.KeyDelimiter, "__"));

            // result<option<string>, error>
            int* result = stackalloc int[4];
            fixed (byte* pointer = utf8)
            {
                Get(pointer, utf8.Length, result);
            }

            if (*(byte*)result != 0)
            {
                throw Error(result);
            }

            value = *(byte*)(result + 1) != 0 ? Take(result[2], result[3]) : null;
            return value is not null;
        }

        private static InvalidOperationException Error(int* result) =>
            new InvalidOperationException("wasi:config/store failed: " + Take(result[2], result[3]));

        private static string Take(int pointer, int length)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            string value = Encoding.UTF8.GetString((byte*)pointer, length);
            NativeMemory.Free((void*)pointer);
            return value;
        }
    }
}
