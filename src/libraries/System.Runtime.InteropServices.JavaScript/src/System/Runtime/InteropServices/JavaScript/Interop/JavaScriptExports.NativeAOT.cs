// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace System.Runtime.InteropServices.JavaScript
{
    // The JS runtime ("src/native/libs/Common/JavaScript") drives the .NET runtime through the functions
    // of the CoreCLR browser host ("src/native/corehost/browserhost") and a few other CoreCLR exports.
    // These are their NativeAOT counterparts. "BrowserHost_ExecuteAssembly" needs the entry point of
    // the application and so lives in "AsyncEntryPointThunkClass.cs", which is compiled into it.
    internal static unsafe partial class JavaScriptExports
    {
        [UnmanagedCallersOnly(EntryPoint = "BrowserHost_CreateHostContract")]
        public static void* CreateHostContract()
        {
            // The host contract is how CoreCLR asks the host for assemblies. We have none to load.
            return null;
        }

        [UnmanagedCallersOnly(EntryPoint = "BrowserHost_InitializeDotnet")]
        public static int InitializeDotnet(int propertyCount, byte** propertyKeys, byte** propertyValues)
        {
            // The runtime is initialized by the first call into managed code, which is this one.
            // What is left to do is to apply the properties of the host and its runtime configuration.
            try
            {
#if FEATURE_WASM_MANAGED_THREADS
                // A threaded runtime runs the finalizers on the finalizer thread, which sends the release of JS
                // objects to the thread which owns them (see "JSThreads.NativeAOT.cs"). Like the Mono runtime does
                // with "InstallMainSynchronizationContext", the main thread gets the JS interop of its realm and a
                // synchronization context, so that the continuations of the code which runs there run there too.

                // Threads may block, like the main thread does. A contended lock of a JSWebWorker is no reason to warn about a deadlock.
                JSProxyContext.ThreadBlockingMode = JSHostImplementation.JSThreadBlockingMode.DangerousAllowBlockingWait;
                JSSynchronizationContext.InstallWebWorkerInterop(isMainThread: true, System.Threading.CancellationToken.None);
#else
                // Finalizers release JS objects, which must not happen while a call between JS and
                // managed code is being marshalled. Like for the other runtimes, they run from the event loop.
                RhSetFinalizationScheduler(&ScheduleFinalization);
#endif

                for (int i = 0; i < propertyCount; i++)
                {
                    string? key = Marshal.PtrToStringUTF8((IntPtr)propertyKeys[i]);
                    if (key is null || IsCoreClrHostProperty(key))
                    {
                        continue;
                    }

                    AppContext.SetData(key, Marshal.PtrToStringUTF8((IntPtr)propertyValues[i]));
                }
            }
            catch (Exception)
            {
                return -1;
            }

            return 0;

            // These describe how CoreCLR finds its assemblies and its host.
            static bool IsCoreClrHostProperty(string key) => key is "TRUSTED_PLATFORM_ASSEMBLIES"
                or "NATIVE_DLL_SEARCH_DIRECTORIES" or "APP_PATHS" or "HOST_RUNTIME_CONTRACT";
        }

        [UnmanagedCallersOnly(EntryPoint = "BrowserHost_ShutdownDotnet")]
        public static int ShutdownDotnet(int exitCode)
        {
            return exitCode;
        }

#if !FEATURE_WASM_MANAGED_THREADS
        [LibraryImport("*")]
        private static partial void RhSetFinalizationScheduler(delegate* unmanaged<void> scheduleFinalization);

        [LibraryImport("libSystem.Native.Browser")]
        private static partial void SystemJS_ScheduleFinalization();

        [UnmanagedCallersOnly]
        private static void ScheduleFinalization()
        {
            SystemJS_ScheduleFinalization();
        }
#else
        // The JS runtime links to the callbacks of the JS timers and the JS thread pool. A threaded CoreLib has
        // neither: its timers and its thread pool run on threads of their own, so nothing schedules these.
        [UnmanagedCallersOnly(EntryPoint = "SystemJS_ExecuteTimerCallback")]
        public static void ExecuteTimerCallback()
        {
        }

        [UnmanagedCallersOnly(EntryPoint = "SystemJS_ExecuteBackgroundJobCallback")]
        public static void ExecuteBackgroundJobCallback()
        {
        }

        // The Mono runtime calls these around a synchronous [JSExport] which JS calls on another thread, so that the
        // called thread doesn't call back into the JS realm which waits for it. The JS of NativeAOT runs a [JSExport] on
        // the thread which calls it, so nothing calls these and JSProxyContext.IsPendingSynchronousCall stays false.
#pragma warning disable CS3016 // Arrays as attribute arguments is not CLS-compliant
        [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
#pragma warning restore CS3016
        public static void BeforeSyncJSExport(JSMarshalerArgument* _)
        {
        }

#pragma warning disable CS3016 // Arrays as attribute arguments is not CLS-compliant
        [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
#pragma warning restore CS3016
        public static void AfterSyncJSExport(JSMarshalerArgument* _)
        {
        }
#endif

        [UnmanagedCallersOnly(EntryPoint = "SystemJS_ExecuteFinalizationCallback")]
        public static void ExecuteFinalizationCallback()
        {
            GC.WaitForPendingFinalizers();
        }

        [UnmanagedCallersOnly(EntryPoint = "SystemJS_ExecuteDiagnosticServerCallback")]
        public static void ExecuteDiagnosticServerCallback()
        {
            // There is no diagnostic server.
        }

        [UnmanagedCallersOnly(EntryPoint = "SystemJS_GetMethodName")]
        public static byte* GetMethodName(void* _)
        {
            // Used by the browser profiler integration, which we do not support.
            return null;
        }

        [UnmanagedCallersOnly(EntryPoint = "GetDotNetRuntimeContractDescriptor")]
        public static void* GetDotNetRuntimeContractDescriptor()
        {
            // There is no cDAC contract descriptor.
            return null;
        }
    }
}
