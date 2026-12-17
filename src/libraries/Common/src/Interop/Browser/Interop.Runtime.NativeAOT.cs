// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static partial class Interop
{
    internal static unsafe partial class Runtime
    {
        private const string JSLibrary = "System.Runtime.InteropServices.JavaScript";

        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_ReleaseCSOwnedObject", StringMarshalling = StringMarshalling.Utf16)]
        internal static unsafe partial void ReleaseCSOwnedObject(IntPtr jsHandle);
        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_BindJSImportST", StringMarshalling = StringMarshalling.Utf16)]
        public static unsafe partial IntPtr BindJSImportST(void* signature);
        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_InvokeJSImportST")]
        public static unsafe partial IntPtr InvokeJSImportST(int importHandle, nint args);
        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_InvokeJSFunction")]
        public static unsafe partial void InvokeJSFunction(IntPtr bound_function_js_handle, nint data);
        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_ResolveOrRejectPromise", StringMarshalling = StringMarshalling.Utf16)]
        public static unsafe partial void ResolveOrRejectPromise(nint data);
        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_CancelPromise", StringMarshalling = StringMarshalling.Utf16)]
        public static unsafe partial void CancelPromise(IntPtr gcHandle);

#if FEATURE_WASM_MANAGED_THREADS
        // The natives which the Mono runtime has for FEATURE_WASM_MANAGED_THREADS. The ones which run on the thread
        // which owns the JS realm are in "DotNetJsThreads.lib.js" of the build integration; the others send the call to
        // that thread, see "JSThreads.NativeAOT.cs".
        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_InvokeJSImportMT")]
        public static unsafe partial void InvokeJSImportSync(nint signature, nint args);
        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_UninstallWebWorkerInterop")]
        public static unsafe partial void UninstallWebWorkerInterop();
        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_ScheduleSynchronizationContext")]
        public static unsafe partial void ScheduleSynchronizationContext();
        [LibraryImport(JSLibrary, EntryPoint = "SystemInteropJS_InstallWebWorkerInterop")]
        private static unsafe partial int InstallWebWorkerInterop(nint proxyContextGCHandle, void* pumpHandler);

        // The JS of NativeAOT calls a [JSExport] on the thread which calls it, so it has no use for the callbacks around
        // a synchronous call of another thread.
#pragma warning disable IDE0060 // Remove unused parameter
        public static unsafe void InstallWebWorkerInterop(nint proxyContextGCHandle, void* beforeSyncJSImport, void* afterSyncJSImport, void* pumpHandler)
#pragma warning restore IDE0060
        {
            if (InstallWebWorkerInterop(proxyContextGCHandle, pumpHandler) == 0)
            {
                // Not a resource string: this is specific to this runtime.
                throw new PlatformNotSupportedException("The web worker of this thread has no JS interop: it could not load the JS runtime of .NET (dotnet.runtime.js).");
            }
        }

        internal static void ReleaseCSOwnedObjectPost(nint targetNativeTID, IntPtr jsHandle)
            => System.Runtime.InteropServices.JavaScript.JSThreads.ReleaseCSOwnedObjectPost(targetNativeTID, jsHandle);
        public static void InvokeJSFunctionSend(nint targetNativeTID, nint functionHandle, nint data)
            => System.Runtime.InteropServices.JavaScript.JSThreads.InvokeJSFunctionSend(targetNativeTID, functionHandle, data);
        public static void InvokeJSImportSyncSend(nint targetNativeTID, nint signature, nint args)
            => System.Runtime.InteropServices.JavaScript.JSThreads.InvokeJSImportSyncSend(targetNativeTID, signature, args);
        public static void InvokeJSImportAsyncPost(nint targetNativeTID, nint signature, nint args)
            => System.Runtime.InteropServices.JavaScript.JSThreads.InvokeJSImportAsyncPost(targetNativeTID, signature, args);
        public static void ResolveOrRejectPromisePost(nint targetNativeTID, nint data)
            => System.Runtime.InteropServices.JavaScript.JSThreads.ResolveOrRejectPromisePost(targetNativeTID, data);
        public static void CancelPromisePost(nint targetNativeTID, nint taskHolderGCHandle)
            => System.Runtime.InteropServices.JavaScript.JSThreads.CancelPromisePost(targetNativeTID, taskHolderGCHandle);
#endif

        #region Not used by NativeAOT
        public static IntPtr RegisterGCRoot(void* start, int bytesSize, IntPtr name) => throw new NotImplementedException();
        public static void DeregisterGCRoot(IntPtr handle) => throw new NotImplementedException();
        public static void AssemblyGetEntryPoint(IntPtr assemblyNamePtr, int auto_insert_breakpoint, void** monoMethodPtrPtr) => throw new NotImplementedException();
        public static void BindAssemblyExports(IntPtr assemblyNamePtr) => throw new NotImplementedException();
        public static void GetAssemblyExport(IntPtr assemblyNamePtr, IntPtr namespacePtr, IntPtr classnamePtr, IntPtr methodNamePtr, int signatureHash, IntPtr* monoMethodPtrPtr) => throw new NotImplementedException();
        #endregion
    }
}
