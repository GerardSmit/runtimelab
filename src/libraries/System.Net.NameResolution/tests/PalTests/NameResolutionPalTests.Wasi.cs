// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: what WASI answers for names which need no network. The tests of these cases which all platforms share are in
// the outer loop, because other platforms ask their resolvers.

using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace System.Net.NameResolution.PalTests
{
    public class NameResolutionPalWasiTests
    {
        [Theory]
        [InlineData("test.123", false)]
        [InlineData("test.123", true)]
        [InlineData("a b", true)]
        public async Task InvalidName_IsHostNotFound(string name, bool justAddresses)
        {
            SocketError error = NameResolutionPal.TryGetAddrInfo(name, justAddresses, AddressFamily.Unspecified, out string _, out string[] _, out IPAddress[] _, out int nativeErrorCode);
            Assert.Equal(SocketError.HostNotFound, error);
            Assert.NotEqual(0, nativeErrorCode);

            SocketException exception = await Assert.ThrowsAsync<SocketException>(() => NameResolutionPal.GetAddrInfoAsync(name, justAddresses, AddressFamily.Unspecified, CancellationToken.None));
            Assert.Equal(SocketError.HostNotFound, exception.SocketErrorCode);
        }

        [Fact]
        public async Task LocalHost_HasTheNameAskedFor()
        {
            SocketError error = NameResolutionPal.TryGetAddrInfo("localhost", justAddresses: false, AddressFamily.Unspecified, out string hostName, out string[] _, out IPAddress[] addresses, out int _);
            Assert.Equal(SocketError.Success, error);
            Assert.Equal("localhost", hostName);
            Assert.NotEmpty(addresses);

            IPHostEntry entry = await (Task<IPHostEntry>)NameResolutionPal.GetAddrInfoAsync("localhost", justAddresses: false, AddressFamily.Unspecified, CancellationToken.None);
            Assert.Equal("localhost", entry.HostName);
        }
    }
}
