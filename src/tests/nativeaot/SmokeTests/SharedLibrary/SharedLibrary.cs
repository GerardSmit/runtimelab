// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

[assembly:DisableRuntimeMarshalling]

namespace SharedLibrary
{
    public class ClassLibrary
    {
        static Thread s_setterThread;
        static int s_primitiveInt;

        // NAOT-LLVM: the kebab-case exports are the WASI component exports (see wit/world.wit). Emscripten writes an export
        // as a JS identifier, which a dash is not, so the browser library has the C-style exports only (and no HTTP test).
        [ModuleInitializer]
        public static void CreateThreadInModuleInitializer()
        {
            // Regression test for https://github.com/dotnet/runtime/issues/107699
            // where creating threads in module initializer would lead to a deadlock.
            // NAOT-LLVM: a build without threads (WebAssembly without WasmEnableThreads) throws
            // PlatformNotSupportedException from Thread.Start, on the same feature switch.
            if (!RuntimeFeature.IsMultithreadingSupported)
            {
                s_primitiveInt = 10;
                return;
            }

            s_setterThread = new Thread(() => { s_primitiveInt = 10; });
            s_setterThread.Start();
        }

#if !BROWSER_LIBRARY
        [UnmanagedCallersOnly(EntryPoint = "returns-primitive-int")]
        public static unsafe int wasmExportReturnsPrimitiveInt()
        {
            return 10;
        }
#endif

        [UnmanagedCallersOnly(EntryPoint = "ReturnsPrimitiveInt", CallConvs = [typeof(CallConvStdcall)])]
        public static int ReturnsPrimitiveInt()
        {
            s_setterThread?.Join();
            return s_primitiveInt;
        }

        [UnmanagedCallersOnly(EntryPoint = "ReturnsPrimitiveBool", CallConvs = [typeof(CallConvStdcall)])]
        public static bool ReturnsPrimitiveBool()
        {
            return true;
        }

#if !BROWSER_LIBRARY
        [UnmanagedCallersOnly(EntryPoint = "returns-primitive-bool")]
        public static unsafe int wasmExportReturnsPrimitiveBool()
        {
            return 1;
        }
#endif

        [UnmanagedCallersOnly(EntryPoint = "ReturnsPrimitiveChar", CallConvs = [typeof(CallConvStdcall)])]
        public static char ReturnsPrimitiveChar()
        {
            return 'a';
        }

#if !BROWSER_LIBRARY
        [UnmanagedCallersOnly(EntryPoint = "returns-primitive-char")]
        public static unsafe int wasmExportReturnsPrimitiveChar()
        {
            return (int)'a';
        }
#endif

        [UnmanagedCallersOnly(EntryPoint = "EnsureManagedClassLoaders", CallConvs = [typeof(CallConvStdcall)])]
        public static void EnsureManagedClassLoaders()
        {
            DoEnsureManagedClassLoaders();
        }

#if !BROWSER_LIBRARY
        [UnmanagedCallersOnly(EntryPoint = "ensure-managed-class-loaders")]
        public static unsafe void wasmExportEnsureManagedClassLoaders()
        {
            DoEnsureManagedClassLoaders();
        }
#endif

        private static void DoEnsureManagedClassLoaders()
        {
            Random random = new Random();
            random.Next();
        }

        [UnmanagedCallersOnly(EntryPoint = "CheckSimpleExceptionHandling", CallConvs = [typeof(CallConvStdcall)])]
        public static int CheckSimpleExceptionHandling()
        {
            return DoCheckSimpleExceptionHandling();
        }

#if !BROWSER_LIBRARY
        [UnmanagedCallersOnly(EntryPoint = "check-simple-exception-handling")]
        public static unsafe int wasmExportCheckSimpleExceptionHandling()
        {
            return DoCheckSimpleExceptionHandling();
        }
#endif

        public static int DoCheckSimpleExceptionHandling()
        {
            int result = 10;

            try
            {
                Console.WriteLine("Throwing exception");
                throw new Exception();
            }
            catch when (result == 10)
            {
                result += 20;
            }
            finally
            {
                result += 70;
            }

            return result;
        }

        private static bool s_collected;

        class ClassWithFinalizer
        {
            ~ClassWithFinalizer() { s_collected = true; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MakeGarbage()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            object[] arr = new object[1024 * 1024];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = new object();

            new ClassWithFinalizer();
        }

        [UnmanagedCallersOnly(EntryPoint = "CheckSimpleGCCollect", CallConvs = [typeof(CallConvStdcall)])]
        public static int CheckSimpleGCCollect()
        {
            return DoCheckSimpleGCCollect();
        }

#if !BROWSER_LIBRARY
        [UnmanagedCallersOnly(EntryPoint = "check-simple-gc-collect")]
        public static unsafe int wasmExportCheckSimpleGcCollect()
        {
            return DoCheckSimpleGCCollect();
        }
#endif

        public static int DoCheckSimpleGCCollect()
        {
            string myString = string.Format("Hello {0}", "world");

            MakeGarbage();

            Console.WriteLine("Triggering GC");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            return s_collected ? (myString == "Hello world" ? 100 : 1) : 2;
        }

#if !BROWSER_LIBRARY
        [UnmanagedCallersOnly(EntryPoint = "test-http")]
        public static unsafe void TestHttp(int port)
        {
            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "PollWasiEventLoopUntilResolvedVoid")]
            static extern void PollWasiEventLoopUntilResolvedVoid(Thread t, Task task);

            Stopwatch stopwatch = Stopwatch.StartNew();
            PollWasiEventLoopUntilResolvedVoid(null, TestHttpAsync((ushort)port));
            stopwatch.Stop();
            Console.WriteLine($"The HTTP test took {stopwatch.ElapsedMilliseconds}ms");

            // Verify that `PollWasiEventLoopUntilResolvedVoid` returned
            // promptly once the main task finished, even if there were other
            // tasks (e.g. the default 100 second HttpClient timeout) still in
            // progress.
            // NAOT-LLVM: the work left over is the answer of /slow-hello, 10 s after it was requested, and the timeout.
            // A poll which waited for either takes more than 10 s; the main task itself takes a few seconds at most.
            Check(stopwatch.ElapsedMilliseconds < 10000, $"the main task did not finish promptly: {stopwatch.ElapsedMilliseconds}ms");
        }
#endif

        // Unlike "Trace.Assert", which can be compiled out, this throws, and so fails the test.
        private static void Check(bool condition, string message = "check failed")
        {
            if (!condition)
            {
                throw new Exception(message);
            }
        }

        private static async Task TestHttpAsync(ushort port)
        {
            using var client = new HttpClient();
            var urlBase = $"http://127.0.0.1:{port}";

            {
                var response = await client.GetAsync($"{urlBase}/hello");
                response.EnsureSuccessStatusCode();
                Check(
                    4 == response.Content.Headers.ContentLength,
                    $"unexpected content length: {response.Content.Headers.ContentLength}"
                );
                Check(
                    "text/plain".Equals(response.Content.Headers.ContentType.ToString()),
                    $"unexpected content type: \"{response.Content.Headers.ContentType}\""
                );
                var content = await response.Content.ReadAsStringAsync();
                Check("hola".Equals(content), $"unexpected content: \"{content}\"");
            }

            {
                var length = 10 * 1024 * 1024;
                var body = new byte[length];
                new Random().NextBytes(body);

                var content = new StreamContent(new MemoryStream(body));
                var type = "application/octet-stream";
                content.Headers.ContentType = new MediaTypeHeaderValue(type);

                var response = await client.PostAsync($"{urlBase}/echo", content);
                response.EnsureSuccessStatusCode();
                Check(
                    length == response.Content.Headers.ContentLength,
                    $"unexpected content length: {response.Content.Headers.ContentLength}"
                );
                Check(
                    type.Equals(response.Content.Headers.ContentType.ToString()),
                    $"unexpected content type: \"{response.Content.Headers.ContentType}\""
                );
                var received = await response.Content.ReadAsByteArrayAsync();
                Check(body.SequenceEqual(received), "unexpected content");
            }

            using var impatientClient = new HttpClient();
            impatientClient.Timeout = TimeSpan.FromMilliseconds(100);
            var stopwatch = new Stopwatch();
            stopwatch.Start();
            try
            {
                await impatientClient.GetAsync($"{urlBase}/slow-hello");
                throw new Exception("request to /slow-hello endpoint should have timed out");
            }
            catch (TaskCanceledException _)
            {
                // The /slow-hello endpoint takes 10 seconds to return a
                // response, whereas we've set a 100ms timeout, so this is
                // expected.
            }
            stopwatch.Stop();
            // The timeout is 100ms and the server answers after 10s, the bounds only tell the two apart.
            Check(stopwatch.ElapsedMilliseconds >= 50, $"the request timed out too early: {stopwatch.ElapsedMilliseconds}ms");
            Check(stopwatch.ElapsedMilliseconds < 8000, $"the request timed out too late: {stopwatch.ElapsedMilliseconds}ms");
        }
    }
}
