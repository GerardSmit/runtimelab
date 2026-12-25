// Runs the SharedLibrary test as an Emscripten module in Node.js: loads SharedLibrary.module.js (the library)
// and calls the C-style exports of SharedLibrary.cs. The WASI-only HTTP test is not part of this run.
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const exportsOf = require('./SharedLibrary.module.js');

// The module is instantiated asynchronously: its exports show up on the module object when it is ready.
for (let waited = 0; typeof exportsOf._ReturnsPrimitiveInt !== 'function'; waited += 10) {
    if (waited > 60000) {
        console.error('SharedLibrary: the module did not start');
        process.exit(6);
    }
    await new Promise((resolve) => setTimeout(resolve, 10));
}

function fail(code, what, value) {
    console.error(`SharedLibrary: ${what} returned ${value}`);
    process.exit(code);
}

const intValue = exportsOf._ReturnsPrimitiveInt();
if (intValue !== 10) fail(1, 'ReturnsPrimitiveInt', intValue);

const boolValue = exportsOf._ReturnsPrimitiveBool();
if (boolValue !== 1) fail(2, 'ReturnsPrimitiveBool', boolValue);

const charValue = exportsOf._ReturnsPrimitiveChar();
if (charValue !== 'a'.charCodeAt(0)) fail(3, 'ReturnsPrimitiveChar', charValue);

// As long as no unmanaged exception is thrown managed class loaders were initialized successfully.
exportsOf._EnsureManagedClassLoaders();

const gcValue = exportsOf._CheckSimpleGCCollect();
if (gcValue !== 100) fail(4, 'CheckSimpleGCCollect', gcValue);

const ehValue = exportsOf._CheckSimpleExceptionHandling();
if (ehValue !== 100) fail(5, 'CheckSimpleExceptionHandling', ehValue);

// TODO-LLVM: lets Node.js end by itself, because "process.exit" can hang in the build of Node.js that comes with the
// Emscripten packages; remove once these packages have a Node.js without that bug. See issue #772.
process.exitCode = 100;
