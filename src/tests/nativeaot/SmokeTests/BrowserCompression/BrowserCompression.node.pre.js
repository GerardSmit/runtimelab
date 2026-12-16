// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NodeJS before version 25 has JSPI behind a flag: run the test again with it. The web workers of the threads share
// the flags of the process, so they don't get here.
if (typeof process == 'object' && process.versions?.node && typeof WebAssembly.Suspending != 'function' && typeof require == 'function') {
    const { spawnSync } = require('node:child_process');
    const { status } = spawnSync(process.execPath, ['--experimental-wasm-jspi', ...process.execArgv, ...process.argv.slice(1)], { stdio: 'inherit' });
    process.exit(status ?? 1);
}
