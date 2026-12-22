// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: asynchronous lookups on WASI wait in the event loop.

using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace System.Net.NameResolution.Tests
{
    public class AsyncLookupWasiTest
    {
        // A name which no resolver has cached, so the host has to ask the network for it.
        private static string NewName() => $"{Guid.NewGuid():N}.example.com";

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsWasi))]
        public async Task TimerFiresWhileLookupIsPending()
        {
            // An answer can still be quicker than the timer, hence the attempts. A lookup which blocks the event
            // loop completes before the timer every time.
            for (int attempt = 0; attempt < 10; attempt++)
            {
                Task<IPAddress[]> lookup = Dns.GetHostAddressesAsync(NewName());
                await Task.Delay(1);
                bool pending = !lookup.IsCompleted;

                try
                {
                    await lookup;
                }
                catch (SocketException)
                {
                }

                if (pending)
                {
                    return;
                }
            }

            Assert.Fail("No timer fired while a lookup was pending.");
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.IsWasi))]
        public async Task PendingLookupIsCanceled()
        {
            // Cancel after a timer has fired, so the lookup has started and waits for the host. A lookup which has ended
            // by then says nothing about cancellation, hence the attempts.
            for (int attempt = 0; attempt < 10; attempt++)
            {
                using var cancellation = new CancellationTokenSource();
                Task<IPAddress[]> addresses = Dns.GetHostAddressesAsync(NewName(), cancellation.Token);
                Task<IPHostEntry> entry = Dns.GetHostEntryAsync(NewName(), cancellation.Token);
                await Task.Delay(1);
                bool pending = !addresses.IsCompleted && !entry.IsCompleted;

                cancellation.Cancel();
                if (pending)
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => addresses);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => entry);

                    // The event loop goes on after it.
                    Assert.NotEmpty(await Dns.GetHostAddressesAsync("localhost"));
                    return;
                }
            }

            Assert.Fail("No lookup was pending after a timer fired.");
        }
    }
}
