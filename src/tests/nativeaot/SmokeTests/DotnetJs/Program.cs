using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
#if WASM_THREADS
using System.Reflection;
#endif

namespace DotnetJs.App;

partial class Program
{
    static int Main(string[] args)
    {
        Console.WriteLine("Hello, DotnetJs!");
        Console.WriteLine($"Args {String.Join(", ", args)}");

        if (args.Length != 3 || args[0] != "A" || args[1] != "B" || args[2] != "C")
            return 11;
            
        var mathResult = Interop.Math(1, 2, 3);
        Console.WriteLine($"Math result is '{mathResult}'");
        if (mathResult != 7)
            return 12;

#if WASM_JSPI
        // With JSPI, the blocking waits in Main return to the event loop, which the entry point (a promise) allows.
        Task.Delay(20).Wait();
        if (Task.Run(() => 6 * 7).Result != 42)
            return 27;
#endif

        return 100;
    }

    static partial class Interop
    {
        [JSImport("interop.math", "main.js")]
        internal static partial int Math(int a, int b, int c);

        [JSExport]
        internal static int Square(int x)
        {
            var result = x * x;
            Console.WriteLine($"Computing square of '{x}' with result '{result}'");
            return result;
        }

        [JSExport]
        internal static string Concat(string a, string b)
        {
            var result = a + b;
            Console.WriteLine($"Concatenating '{a}' and '{b}' with result '{result}'");
            return result;
        }

        [JSExport]
        internal static void Throw() => throw new Exception("This is a test exception");

        [JSExport]
        internal static async Task<int> Async(Task task, bool throwAfterAwait)
        {
            Console.WriteLine($"Async method started");
            await task;
            if (throwAfterAwait)
                throw new Exception("Async throwAfterAwait");

            Console.WriteLine("Async method completed");
            return 87;
        }

        [JSExport]
        internal static async Task<int> AsyncWithCancel(string url)
        {
            // The URL is a local server which does not answer before the request is cancelled.
            Console.WriteLine("Fire HTTP");
            using var cts = new CancellationTokenSource();
            using var http = new HttpClient();
            var responseTask = http.GetStringAsync(url, cts.Token);

            Console.WriteLine("Wait");
            await Task.Delay(10);
            Console.WriteLine("Cancel");
            cts.Cancel();

            try
            {
                await responseTask;
            }
            catch (OperationCanceledException e)
            {
                Console.WriteLine($"Expected Exception with message '{e.Message}'");
                return 0;
            }
            catch (Exception e)
            {
                Console.WriteLine($"Unexpected Exception {e}");
                return 1;
            }

            return 2;
        }
        
        [JSExport]
        internal static async Task<bool> AwaitResumesOnMainThread()
        {
            // On a threaded build, the work runs on a thread pool thread, and the continuation back on the main thread.
            int threadId = Environment.CurrentManagedThreadId;
            int workThreadId = await Task.Run(() =>
            {
#if WASM_THREADS
                // Outlasts the turn of the event loop, so that NodeJS has nothing but the promise to wait for.
                Thread.Sleep(100);
#endif
                return Environment.CurrentManagedThreadId;
            });
            Console.WriteLine($"Awaited work on thread {workThreadId} from thread {threadId}, resumed on thread {Environment.CurrentManagedThreadId}");
            return Environment.CurrentManagedThreadId == threadId && Math(1, 2, 3) == 7;
        }

#if WASM_THREADS
        [JSImport("interop.countCall", "main.js")]
        internal static partial int CountCall();

        [JSImport("interop.getCalls", "main.js")]
        internal static partial int GetCalls();

        [JSImport("globalThis.eval")]
        internal static partial int Eval(string code);

        [JSImport("globalThis.Math.max")]
        internal static partial int MathMax(int a, int b);

        [JSImport("globalThis.dotnetWorkerDelay")]
        internal static partial Task<int> WorkerDelay(int milliseconds);

        // A thread without JS interop of its own sends its JS calls to the main thread, which runs them from its
        // event loop: here while the JSExport awaits.
        [JSExport]
        internal static async Task<bool> ThreadCallsMainThreadJS()
        {
            int threadResult = await Task.Run(() => Math(1, 2, 3));
            Console.WriteLine($"JS interop on a thread pool thread: {threadResult}");
            return threadResult == 7;
        }

        // While the main thread waits inside the runtime, it doesn't run the JS calls of other threads, which could
        // call back into managed code in the middle of the wait. They run once it returns to its event loop.
        [JSExport]
        internal static async Task<bool> MainThreadWaitDefersThreadJS()
        {
            int callsBefore = GetCalls();
            Task<int> call = Task.Run(() => CountCall());
            Thread.Sleep(500);
            int callsDuringWait = GetCalls();
            await call;
            int callsAfter = GetCalls();
            Console.WriteLine($"JS calls of another thread: {callsBefore} before, {callsDuringWait} during the wait of the main thread, {callsAfter} after");
            return callsDuringWait == callsBefore && callsAfter == callsBefore + 1;
        }

        // A JSWebWorker runs its JS interop in the JS realm of its own web worker, and the continuations of its awaits
        // on its own thread.
        [JSExport]
        internal static async Task<bool> JSWebWorkerCallsJS()
        {
            int mainThreadId = Environment.CurrentManagedThreadId;
            int workerThreadId = 0;
            int probe = 0;
            int max = 0;
            int delayed = 0;
            bool resumedOnWorker = false;
            await RunOnJSWebWorker(async () =>
            {
                workerThreadId = Environment.CurrentManagedThreadId;
                JSObject global = JSHost.GlobalThis;
                global.SetProperty("dotnetJSWebWorkerProbe", 42);
                probe = global.GetPropertyAsInt32("dotnetJSWebWorkerProbe");
                max = MathMax(3, 7);

                await Task.Delay(10);
                resumedOnWorker = Environment.CurrentManagedThreadId == workerThreadId;

                // a promise of the realm of the worker
                Eval("globalThis.dotnetWorkerDelay = (ms) => new Promise(resolve => setTimeout(() => resolve(ms), ms)); 0");
                delayed = await WorkerDelay(20);
                resumedOnWorker &= Environment.CurrentManagedThreadId == workerThreadId;
            });
            bool mainHasProbe = JSHost.GlobalThis.HasProperty("dotnetJSWebWorkerProbe");
            Console.WriteLine($"JSWebWorker on thread {workerThreadId} (main {mainThreadId}): probe {probe}, max {max}, delayed {delayed}, resumed on the worker {resumedOnWorker}, probe on the main thread {mainHasProbe}");
            return workerThreadId != mainThreadId && probe == 42 && max == 7 && delayed == 20 && resumedOnWorker && !mainHasProbe;
        }

        // JSWebWorker is not in the reference assembly yet.
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, "System.Runtime.InteropServices.JavaScript.JSWebWorker", "System.Runtime.InteropServices.JavaScript")]
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Kept by the DynamicDependency.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Kept by the DynamicDependency.")]
        private static Task RunOnJSWebWorker(Func<Task> body)
        {
            Type type = typeof(JSHost).Assembly.GetType("System.Runtime.InteropServices.JavaScript.JSWebWorker", throwOnError: true)!;
            MethodInfo runAsync = type.GetMethod("RunAsync", [typeof(Func<Task>)])!;
            return (Task)runAsync.Invoke(null, [body])!;
        }
#endif

        [JSExport]
        internal static bool JSObject(JSObject jsObject)
        {
            Console.WriteLine($"Got JSObject '{jsObject}'");
            var x = jsObject.GetPropertyAsInt32("x");
            Console.WriteLine($"Property x is '{x}'");
            jsObject.SetProperty("y", x + 1);
            return x == 42;
        }
        
        [JSExport]
        [return: JSMarshalAs<JSType.Function<JSType.Number>>()]
        internal static Func<int> DelegateMarshalling([JSMarshalAs<JSType.Function<JSType.String>>()] Func<string> getLocation, [JSMarshalAs<JSType.Function<JSType.String>>()] Action<string> log)
        {
            Console.WriteLine($"Got Func '{getLocation}' and '{log}'");
            log($"Wrapping value in C# '{getLocation()}'");
            return () => 42;
        }
    }
}
