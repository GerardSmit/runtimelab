// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;

namespace System.Net.Sockets.Tests
{
    public class SocketEventLoopWasiTest
    {
        // A socket which is ready when the event loop asks for its pollables, here after a connect that failed during a
        // blocking "poll". The completion must not run in the middle of the event loop, which would lose what it waits for.
        [Fact]
        public async Task CompletionOfReadySocket_CanWait()
        {
            using var closed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            closed.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var connect = new SocketAsyncEventArgs { RemoteEndPoint = closed.LocalEndPoint };
            var waited = new TaskCompletionSource<SocketError>();
            connect.Completed += async (_, args) =>
            {
                await Task.Delay(10);
                waited.SetResult(args.SocketError);
            };

            Assert.True(client.ConnectAsync(connect));

            // "Socket.Poll" is not supported on WASI. Its native function makes wasi-libc notice the failure.
            var pollEvent = new PollEvent { FileDescriptor = (int)client.Handle, Events = 0x0004 /* PAL_POLLOUT */ };
            Assert.Equal(0, SystemNative_Poll(ref pollEvent, 1, 30_000, out _));

            Assert.NotEqual(SocketError.Success, await waited.Task);
        }

        private struct PollEvent
        {
            public int FileDescriptor;
            public short Events;
            public short TriggeredEvents;
        }

        [DllImport("libSystem.Native")]
        private static extern int SystemNative_Poll(ref PollEvent pollEvent, uint eventCount, int milliseconds, out uint triggered);
    }
}
