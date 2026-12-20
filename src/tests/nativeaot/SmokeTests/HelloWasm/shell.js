// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Allows testing of Wasm imports from a named module

var Module = {
    'instantiateWasm': function (info, successCallback) {

        // Provide the import from a module named "ModuleName".
        info['ModuleName'] = {
            ModuleFunc: functionInModule,
            // Returns the HRESULT, which the PreserveSig = false marshalling turns into an exception.
            Ping: functionInModule,
        };

        // Names that join to the same string: "CollideModule_a_b" + "c" and "CollideModule_a" + "b_c".
        info['CollideModule_a_b'] = { c: () => 11 };
        info['CollideModule_a'] = { b_c: () => 22 };

        // Same function in different modules
        info['ModuleName1'] = {
            CommonFunctionName: functionInModule,
            CommonWasmImportFunctionName: functionInModule,
        };
        info['ModuleName2'] = {
            CommonFunctionName: functionInModule2,
        };

        // Check that we have the right imports after having instantiated the module.
        function receiveInstantiationResult(result) {
            const wasmImports = WebAssembly.Module.imports(result['module']);
            const dupImport = (element) => element.module == 'ModuleName' && element.name == 'DupImportTest' && element.kind == 'function';
            if (wasmImports.some(dupImport)) {
                throw 'DupImportTest was imported when it should have been removed as a duplicate.';
            }

            return successCallback(result['instance'], result['module']);
        }

        instantiateAsync(wasmBinary, findWasmBinary(), info).then(receiveInstantiationResult);
        return {};
    },
};

function functionInModule(p) {
    return p;
}

// Do something different to functionInModule so we can test we have called the correct function.
function functionInModule2(p) {
    return p + 1;
}
