// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

import type { LoaderConfig } from "./types";

import RuntimeFlavor from "consts:runtimeFlavor";

// NAOT-LLVM: the interop adds a performance.measure entry for each call between JS and .NET and for each binding.
// That costs startup time (about 6 ms of the startup of the Blazor template), and the page keeps every entry, so
// they pile up in a long-running app. On NativeAOT, the entries are only made when asked for: with diagnostic
// tracing, or with the environment variable DOTNET_WASM_PERFORMANCE_MEASURE=1.
export function isPerfMeasureEnabled(config: LoaderConfig | undefined): boolean {
    if (!globalThis.performance || typeof globalThis.performance.measure !== "function") {
        return false;
    }
    if (RuntimeFlavor !== "NativeAOT") {
        return true;
    }
    return !!config && (config.diagnosticTracing === true || config.environmentVariables?.["DOTNET_WASM_PERFORMANCE_MEASURE"] === "1");
}
