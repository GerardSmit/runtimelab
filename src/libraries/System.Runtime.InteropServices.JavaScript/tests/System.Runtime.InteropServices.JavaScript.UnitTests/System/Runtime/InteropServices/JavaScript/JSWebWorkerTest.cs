// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace System.Runtime.InteropServices.JavaScript.Tests
{
    // NAOT-LLVM: JSWebWorker runs managed code on a web worker, which has the JS interop of a JS realm of its own.
    // These tests are only built for threaded runtimes.
    [ConditionalClass(typeof(PlatformDetection), nameof(PlatformDetection.IsMultithreadingSupported))]
    public class JSWebWorkerTest
    {
        [Fact]
        public async Task RunsOnAnotherThreadAndReturnsTheResult()
        {
            int testThreadId = Environment.CurrentManagedThreadId;

            int workerThreadId = await JSWebWorker.RunAsync(() => Task.FromResult(Environment.CurrentManagedThreadId));

            Assert.NotEqual(testThreadId, workerThreadId);
        }

        [Fact]
        public async Task RunsInTheRealmOfTheWorker()
        {
            Assert.Null(JSHost.GlobalThis.GetPropertyAsJSObject("WorkerGlobalScope"));

            bool isWorkerRealm = await JSWebWorker.RunAsync(() =>
            {
                using JSObject workerScope = JSHost.GlobalThis.GetPropertyAsJSObject("WorkerGlobalScope");
                return Task.FromResult(workerScope != null);
            });

            Assert.True(isWorkerRealm);
        }

        [Fact]
        public async Task GlobalsOfTheWorkerAreNotVisibleOnTheMainThread()
        {
            const string name = "jsWebWorkerTestProbe";

            int probe = await JSWebWorker.RunAsync(() =>
            {
                JSHost.GlobalThis.SetProperty(name, 42);
                return Task.FromResult(JSHost.GlobalThis.GetPropertyAsInt32(name));
            });

            Assert.Equal(42, probe);
            Assert.False(JSHost.GlobalThis.HasProperty(name));
        }

        [Fact]
        public async Task ContinuationsOfAwaitsRunOnTheThreadOfTheWorker()
        {
            bool resumedOnWorker = await JSWebWorker.RunAsync(async () =>
            {
                int workerThreadId = Environment.CurrentManagedThreadId;

                await Task.Delay(10);
                bool afterDelay = Environment.CurrentManagedThreadId == workerThreadId;

                await Task.Yield();
                bool afterYield = Environment.CurrentManagedThreadId == workerThreadId;

                return afterDelay && afterYield;
            });

            Assert.True(resumedOnWorker);
        }

        [Fact]
        public async Task AwaitsAPromiseOfTheRealmOfTheWorker()
        {
            int result = await JSWebWorker.RunAsync(async () =>
            {
                int workerThreadId = Environment.CurrentManagedThreadId;

                // the module is imported in the realm of the worker, which has its own instance of it
                using JSObject module = await JSHost.ImportAsync("JavaScriptTestHelper", "../JavaScriptTestHelper.mjs");
                await JavaScriptTestHelper.Delay(5);

                return Environment.CurrentManagedThreadId == workerThreadId ? 7 : -1;
            });

            Assert.Equal(7, result);
        }

        [Fact]
        public async Task ExceptionOfTheBodyFlowsToTheCaller()
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => JSWebWorker.RunAsync<int>(() => throw new InvalidOperationException("worker")));
        }

        [Fact]
        public async Task CancellationStopsTheWorker()
        {
            using var cts = new CancellationTokenSource();
            Task running = JSWebWorker.RunAsync(() => Task.Delay(Timeout.Infinite), cts.Token);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
    }
}
