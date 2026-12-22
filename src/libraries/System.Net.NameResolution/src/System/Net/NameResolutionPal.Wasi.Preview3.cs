// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace System.Net
{
    // NAOT-LLVM: asynchronous lookups on WASI preview 3 (WasiVersion=p3) await the async "resolve-addresses" of
    // wasi:sockets/ip-name-lookup@0.3.0. See WasiPreview3Dns.wit in the build integration.
    internal static partial class NameResolutionPal
    {
        // The switch of the event loop of preview 3 in CoreLib, which the build integration always passes.
        [FeatureSwitchDefinition("System.Threading.WasiAsyncEventLoop.IsSupported")]
        private static bool IsPreview3 => AppContext.TryGetSwitch("System.Threading.WasiAsyncEventLoop.IsSupported", out bool isSupported) && isSupported;

        // result<list<ip-address>, error-code>
        private const int ResultSize = 20;

        // variant ip-address: the discriminant, and at offset 2 four bytes or eight 16-bit groups.
        private const int AddressSize = 18;

        private static async Task<IPHostEntry> ResolveEntryPreview3Async(string hostName, AddressFamily family, CancellationToken cancellationToken) =>
            new IPHostEntry
            {
                HostName = hostName,
                Aliases = Array.Empty<string>(),
                AddressList = await ResolveAddressesPreview3Async(hostName, family, cancellationToken).ConfigureAwait(false),
            };

        private static async Task<IPAddress[]> ResolveAddressesPreview3Async(string hostName, AddressFamily family, CancellationToken cancellationToken)
        {
            // The compiler only removes code behind the switch in the same method. Where the whole assembly is kept, as in
            // the Pal tests, this keeps the import out of applications for other WASI versions.
            if (!IsPreview3)
            {
                throw new PlatformNotSupportedException();
            }

            // The host reads the name and writes the result until the call completes.
            nint name = Marshal.StringToCoTaskMemUTF8(hostName);
            nint result = Marshal.AllocHGlobal(ResultSize);
            try
            {
                await WasiAsync.FromSubtask(ResolveAddressesImport(name, Encoding.UTF8.GetByteCount(hostName), result), cancellationToken).ConfigureAwait(false);
                return ReadAddresses(result, family);
            }
            finally
            {
                Marshal.FreeCoTaskMem(name);
                Marshal.FreeHGlobal(result);
            }
        }

        private static unsafe IPAddress[] ReadAddresses(nint resultPointer, AddressFamily family)
        {
            byte* result = (byte*)resultPointer;
            var addresses = new List<IPAddress>();
            if (result[0] == 0)
            {
                byte* list = (byte*)*(nint*)(result + 4);
                int count = *(int*)(result + 8);
                Span<byte> bytes = stackalloc byte[16];
                for (int i = 0; i < count; i++)
                {
                    byte* entry = list + (i * AddressSize);
                    IPAddress address;
                    if (entry[0] == 0)
                    {
                        address = new IPAddress(new ReadOnlySpan<byte>(entry + 2, 4));
                    }
                    else
                    {
                        ushort* groups = (ushort*)(entry + 2);
                        for (int group = 0; group < 8; group++)
                        {
                            bytes[2 * group] = (byte)(groups[group] >> 8);
                            bytes[(2 * group) + 1] = (byte)groups[group];
                        }
                        address = new IPAddress(bytes);
                    }

                    if ((address.AddressFamily != AddressFamily.InterNetworkV6 || SocketProtocolSupportPal.OSSupportsIPv6) &&
                        (family == AddressFamily.Unspecified || address.AddressFamily == family) &&
                        !addresses.Contains(address))
                    {
                        addresses.Add(address);
                    }
                }

                if (count != 0)
                {
                    // The host allocated the list with "cabi_realloc", which is realloc of the C library.
                    NativeMemory.Free(list);
                }
            }
            else
            {
                // variant error-code { access-denied, invalid-argument, name-unresolvable, temporary-resolver-failure,
                //                      permanent-resolver-failure, other(option<string>) }
                byte error = result[4];
                if (error == 5 && result[8] != 0 && *(int*)(result + 16) != 0)
                {
                    NativeMemory.Free((void*)*(nint*)(result + 12));
                }

                throw new SocketException((int)(error switch
                {
                    // As on preview 2: a name which the host rejects is an unknown host.
                    1 or 2 => SocketError.HostNotFound,
                    3 => SocketError.TryAgain,
                    _ => SocketError.NoRecovery,
                }));
            }

            // As on preview 2: no address of the family which was asked for is an unknown host.
            if (addresses.Count == 0)
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }

            return addresses.ToArray();
        }

#pragma warning disable SYSLIB1054 // LibraryImport does not pass WasmImportLinkage on to the import that it generates.
        [DllImport("wasi:sockets/ip-name-lookup@0.3.0", EntryPoint = "[async-lower]resolve-addresses"), WasmImportLinkage]
        private static extern int ResolveAddressesImport(nint name, int nameLength, nint result);
#pragma warning restore SYSLIB1054
    }
}
