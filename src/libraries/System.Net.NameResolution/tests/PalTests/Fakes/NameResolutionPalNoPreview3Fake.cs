// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: stands in for NameResolutionPal.Wasi.Preview3.cs where the tests are not built for WASI preview 3.

using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace System.Net
{
    internal static partial class NameResolutionPal
    {
        private static bool IsPreview3 => false;

        private static Task<IPAddress[]> ResolveAddressesPreview3Async(string hostName, AddressFamily family, CancellationToken cancellationToken) =>
            throw new PlatformNotSupportedException();

        private static Task<IPHostEntry> ResolveEntryPreview3Async(string hostName, AddressFamily family, CancellationToken cancellationToken) =>
            throw new PlatformNotSupportedException();
    }
}
