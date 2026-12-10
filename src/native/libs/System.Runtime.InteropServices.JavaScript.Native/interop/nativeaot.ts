// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: on NativeAOT the [JSExport] wrappers and the registration method of each assembly
// are WASM exports, found by name. There is no reflection based lookup on the managed side.

import { dotnetAssert, Module } from "./cross-module";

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

function getWasmExport(exportName: string, description: string): Function {
    const exportFunc = (Module as any)["_" + exportName];
    dotnetAssert.check(exportFunc, `Missing WASM export '${exportName}' (for ${description})`);
    return exportFunc;
}

export function getJSExportWrapper(assemblyName: string, namespaceName: string, shortClassName: string, methodName: string, signatureHash: number): Function {
    const namespaceNameWithDot = namespaceName ? `${namespaceName}.` : "";
    const fqn = `[${assemblyName}]${namespaceNameWithDot}${shortClassName}:${methodName}`;
    return getWasmExport(fixupSymbolName(`${fqn}_${signatureHash}`), `[JSExport] ${fqn}`);
}

export function bindAssemblyExportsByWasmExport(assemblyName: string): void {
    if (assemblyName.endsWith(".dll")) {
        assemblyName = assemblyName.substring(0, assemblyName.length - 4);
    }
    const exportName = `${assemblyName}__GeneratedInitializer__Register_`.replace(/\./g, "_");
    getWasmExport(exportName, `the [JSExport] registration of assembly '${assemblyName}'`)();
}
