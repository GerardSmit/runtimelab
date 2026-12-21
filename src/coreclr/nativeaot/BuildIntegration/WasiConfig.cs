// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Compiled into the application by WasiConfig=true: an IConfiguration provider over wasi:config/store.

#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Microsoft.Extensions.Configuration
{
    internal static class WasiConfigurationExtensions
    {
        // Adds the values that the host passes through wasi:config/store. A "__" in a key separates configuration
        // sections, as in the environment variable provider.
        public static IConfigurationBuilder AddWasiConfig(this IConfigurationBuilder builder) =>
            builder.Add(new WasiConfigurationSource());
    }

    internal sealed class WasiConfigurationSource : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new WasiConfigurationProvider();
    }

    internal sealed unsafe class WasiConfigurationProvider : ConfigurationProvider
    {
        private const string Store = "wasi:config/store@0.2.0-rc.1";

        // The results are lowered into the return area as 32-bit words, and the host allocates their strings and lists.
        [DllImport(Store, EntryPoint = "get"), WasmImportLinkage]
        private static extern void Get(byte* key, int keyLength, int* result);

        [DllImport(Store, EntryPoint = "get-all"), WasmImportLinkage]
        private static extern void GetAll(int* result);

        public override void Load()
        {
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

        // A key which was not there when the values were loaded is asked for again.
        public override bool TryGet(string key, out string? value)
        {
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
