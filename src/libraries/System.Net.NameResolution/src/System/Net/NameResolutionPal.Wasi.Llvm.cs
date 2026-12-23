// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace System.Net
{
    // Asynchronous lookups on WASI wait for the host in the event loop, instead of blocking it in getaddrinfo.
    internal static partial class NameResolutionPal
    {
        public static bool SupportsGetAddrInfoAsync => true;

        private enum ResolveState
        {
            Address = 0,
            Pending = 1,
            End = 2,
        }

        [LibraryImport(Interop.Libraries.SystemNative, EntryPoint = "SystemNative_StartResolveAddresses", StringMarshalling = StringMarshalling.Utf8)]
        private static unsafe partial int StartResolveAddresses(byte* name, int nameLength, int* stream);

        [LibraryImport(Interop.Libraries.SystemNative, EntryPoint = "SystemNative_ResolveNextAddress")]
        private static unsafe partial int ResolveNextAddress(int stream, Interop.Sys.IPAddress* address, ResolveState* state);

        [LibraryImport(Interop.Libraries.SystemNative, EntryPoint = "SystemNative_SubscribeResolveAddresses")]
        private static partial int SubscribeResolveAddresses(int stream);

        [LibraryImport(Interop.Libraries.SystemNative, EntryPoint = "SystemNative_DropResolveAddresses")]
        private static partial void DropResolveAddresses(int stream);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "RegisterWasiPollableHandle")]
        private static extern Task RegisterWasiPollableHandle(Thread? thread, int handle, bool ownsPollable, CancellationToken cancellationToken);

        // Returns null for the caller to use the thread pool: where there is no asynchronous lookup (preview 1), and for
        // an IP address, which needs no lookup and keeps the results of getaddrinfo.
        internal static unsafe Task? GetAddrInfoAsync(string hostName, bool justAddresses, AddressFamily family, CancellationToken cancellationToken)
        {
            // As TryGetAddrInfo: an empty name is the local host.
            if (hostName.Length == 0)
            {
                hostName = Dns.GetHostName();
            }

            if (IPAddress.TryParse(hostName, out IPAddress? literal))
            {
                // A numeric address of another family has no addresses. The getaddrinfo of WASI SDK 33 says so with an
                // empty result, the one of 35 with an error.
                if (family != AddressFamily.Unspecified && literal.AddressFamily != family)
                {
                    return justAddresses ?
                        Task.FromResult(Array.Empty<IPAddress>()) :
                        Task.FromResult(new IPHostEntry { HostName = hostName, Aliases = Array.Empty<string>(), AddressList = Array.Empty<IPAddress>() });
                }

                return null;
            }

            if (IsPreview3)
            {
                return justAddresses ?
                    ResolveAddressesPreview3Async(hostName, family, cancellationToken) :
                    ResolveEntryPreview3Async(hostName, family, cancellationToken);
            }

            byte[] name = System.Text.Encoding.UTF8.GetBytes(hostName);
            int stream;
            int error;
            fixed (byte* pointer = name)
            {
                error = StartResolveAddresses(pointer, name.Length, &stream);
            }

            if (error < 0)
            {
                return null;
            }

            return justAddresses ?
                ResolveAddressesAsync(stream, error, family, cancellationToken) :
                ResolveEntryAsync(hostName, stream, error, family, cancellationToken);
        }

        private static async Task<IPHostEntry> ResolveEntryAsync(string hostName, int stream, int startError, AddressFamily family, CancellationToken cancellationToken) =>
            new IPHostEntry
            {
                HostName = hostName,
                Aliases = Array.Empty<string>(),
                AddressList = await ResolveAddressesAsync(stream, startError, family, cancellationToken).ConfigureAwait(false),
            };

        private static async Task<IPAddress[]> ResolveAddressesAsync(int stream, int startError, AddressFamily family, CancellationToken cancellationToken)
        {
            ThrowIfFailed(startError);

            var addresses = new List<IPAddress>();
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    ResolveState state = ReadNext(stream, family, addresses);
                    if (state == ResolveState.End)
                    {
                        break;
                    }

                    if (state == ResolveState.Pending)
                    {
                        // The loop owns the pollable and drops it before the task ends, also when it is canceled.
                        await RegisterWasiPollableHandle(null, SubscribeResolveAddresses(stream), ownsPollable: true, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                DropResolveAddresses(stream);
            }

            // As getaddrinfo: no address of the family which was asked for is an unknown host.
            if (addresses.Count == 0)
            {
                ThrowIfFailed((int)Interop.Sys.GetAddrInfoErrorFlags.EAI_NONAME);
            }

            return addresses.ToArray();
        }

        private static unsafe ResolveState ReadNext(int stream, AddressFamily family, List<IPAddress> addresses)
        {
            Interop.Sys.IPAddress native;
            ResolveState state = default;
            ThrowIfFailed(ResolveNextAddress(stream, &native, &state));

            if (state == ResolveState.Address && (!native.IsIPv6 || SocketProtocolSupportPal.OSSupportsIPv6))
            {
                IPAddress address = native.GetIPAddress();
                if ((family == AddressFamily.Unspecified || address.AddressFamily == family) && !addresses.Contains(address))
                {
                    addresses.Add(address);
                }
            }

            return state;
        }

        private static void ThrowIfFailed(int error)
        {
            if (error != 0)
            {
                throw new SocketException((int)GetSocketErrorForNativeError(error));
            }
        }
    }
}
