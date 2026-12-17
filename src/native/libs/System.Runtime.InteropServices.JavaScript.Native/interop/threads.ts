// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: the JS interop of a threaded NativeAOT build (WasmEnableThreads), which System.Runtime.InteropServices.JavaScript
// builds with FEATURE_WASM_MANAGED_THREADS. Each JS realm runs its JS interop for the threads which own it: the
// browser's main thread, and the thread of each JSWebWorker on the web worker which hosts it. Managed code sends the
// calls of other threads to the thread which owns the JS objects (see "JSThreads.NativeAOT.cs"), which runs them here.
// The functions are called through the natives of "DotNetJsThreads.lib.js" of the build integration.

import type { GCHandle, JSFunctionSignature, JSMarshalerArguments } from "./types";
import { MarshalerType } from "./types";

import { Module } from "./cross-module";
import { endForceDisposeProxies, forceDisposeProxies, jsImportWrapperByFnHandle } from "./gc-handles";
import { bindJsImport } from "./invoke-js";
import { getArg, getSig, getSignatureHandle, getSignatureType, isReceiverShouldFree, jsInteropState } from "./marshal";
import { marshalExceptionToCs, marshalTaskToCs } from "./marshal-to-cs";
import { assertRuntimeRunning, fixupPointer } from "./utils";

// Called on the thread which owns the JS realm, when it installs its JS interop: the main thread at startup, and the
// thread of a JSWebWorker when it starts.
export function installWebWorkerInterop(proxyGCHandle: GCHandle): void {
    // A worker hosts the threads of several JSWebWorkers one after another.
    endForceDisposeProxies();
    jsInteropState.proxyGCHandle = proxyGCHandle;
}

// Called on the thread of a JSWebWorker when it ends: the proxies of the realm belong to its proxy context.
export function uninstallWebWorkerInterop(): void {
    forceDisposeProxies(true, false);
    jsInteropState.proxyGCHandle = undefined;
}

// Like the Mono runtime, the imports are bound on each realm the first time they are called there. The import handle
// comes from the signature, which managed code keeps alive on a threaded build.
export function invokeJSImportMT(signature: JSFunctionSignature, args: JSMarshalerArguments): void {
    assertRuntimeRunning();
    signature = fixupPointer(signature, 0);
    args = fixupPointer(args, 0);
    const functionHandle = getSignatureHandle(signature);
    let boundFn = jsImportWrapperByFnHandle[<any>functionHandle];
    if (!boundFn) {
        try {
            boundFn = bindJsImport(signature);
        } catch (ex: any) {
            // the caller could be on another thread: the failure goes where it waits for the result
            const res = getArg(args, 1);
            if (getSignatureType(getSig(signature, 1)) === MarshalerType.Task) {
                marshalTaskToCs(res, Promise.reject(ex));
            } else {
                marshalExceptionToCs(<any>args, ex);
            }
            if (isReceiverShouldFree(args)) {
                Module._free(args as any);
            }
            return;
        }
    }
    boundFn(args);
}
