// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Deployed with the JSPI variant of the test only; "main.js" imports it when it exists. NodeJS before version 25 has
// JSPI behind a flag: run the test again with it.
import { spawnSync } from 'node:child_process';

if (typeof WebAssembly.Suspending != 'function') {
    const { status } = spawnSync(process.execPath, ['--experimental-wasm-jspi', ...process.execArgv, ...process.argv.slice(1)], { stdio: 'inherit' });
    process.exit(status ?? 1);
}
