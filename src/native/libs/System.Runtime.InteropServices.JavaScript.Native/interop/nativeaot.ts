// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: on NativeAOT the [JSExport] wrappers and the registration method of each assembly
// are WASM exports, found by name. Assemblies built with the JSExport generator of dotnet/runtime (the
// ones from NuGet packages, like Blazor's) have no such exports; they are bound with reflection on the
// managed side, as with CoreCLR.

import { dotnetApi, Module } from "./cross-module";
import { ENVIRONMENT_IS_NODE } from "./per-module";

const charsToReplace = [".", "-", "+"];

// Keep in sync with "JSExportGenerator.FixupSymbolName".
function fixupSymbolName(name: string): string {
    let result = "";
    for (let index = 0; index < name.length; index++) {
        const b = name[index];
        if ((b >= "0" && b <= "9") ||
            (b >= "a" && b <= "z") ||
            (b >= "A" && b <= "Z") ||
            (b == "_")) {
            result += b;
        } else if (charsToReplace.includes(b)) {
            result += "_";
        } else {
            result += `_${b.charCodeAt(0).toString(16).toUpperCase()}_`;
        }
    }

    return result;
}

function findWasmExport(exportName: string): Function | undefined {
    return (Module as any)["_" + exportName];
}

export function findJSExportWrapper(assemblyName: string, namespaceName: string, shortClassName: string, methodName: string, signatureHash: number): Function | undefined {
    const namespaceNameWithDot = namespaceName ? `${namespaceName}.` : "";
    const fqn = `[${assemblyName}]${namespaceNameWithDot}${shortClassName}:${methodName}`;
    return findWasmExport(fixupSymbolName(`${fqn}_${signatureHash}`));
}

// Returns false when the assembly has no registration export.
export function tryBindAssemblyExportsByWasmExport(assemblyName: string): boolean {
    if (assemblyName.endsWith(".dll")) {
        assemblyName = assemblyName.substring(0, assemblyName.length - 4);
    }
    const register = findWasmExport(`${assemblyName}__GeneratedInitializer__Register_`.replace(/\./g, "_"));
    register?.();
    return register !== undefined;
}

// On a threaded build (WasmEnableThreads), the task behind a promise may complete on another thread, which posts
// the completion to the main thread. NodeJS does not wait for that: Emscripten unrefs the workers of the threads, and
// the main thread waits for the posted completion with Atomics.waitAsync, which keeps no handle. So NodeJS could exit
// with the promise still pending. A timer keeps it running while the task of a promise is pending.
const pendingTasks = new WeakSet<object>();
let pendingTaskCount = 0;
let keepAliveTimer: ReturnType<typeof setInterval> | undefined;

export function keepAliveWhileTaskPending(holder: object): void {
    if (!ENVIRONMENT_IS_NODE || !(dotnetApi.localHeapViewU8().buffer instanceof SharedArrayBuffer)) {
        return;
    }
    pendingTasks.add(holder);
    if (pendingTaskCount++ === 0) {
        keepAliveTimer = globalThis.setInterval(() => { }, 1 << 30);
    }
}

export function releaseTaskKeepAlive(holder: object | undefined): void {
    if (holder === undefined || !pendingTasks.delete(holder)) {
        return;
    }
    if (--pendingTaskCount === 0) {
        globalThis.clearInterval(keepAliveTimer);
        keepAliveTimer = undefined;
    }
}
