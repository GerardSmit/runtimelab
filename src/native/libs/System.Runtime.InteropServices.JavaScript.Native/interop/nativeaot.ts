// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: on NativeAOT the [JSExport] wrappers and the registration method of each assembly
// are WASM exports, found by name. Assemblies built with the JSExport generator of dotnet/runtime (the
// ones from NuGet packages, like Blazor's) have no such exports; they are bound with reflection on the
// managed side, as with CoreCLR.

import { Module } from "./cross-module";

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
