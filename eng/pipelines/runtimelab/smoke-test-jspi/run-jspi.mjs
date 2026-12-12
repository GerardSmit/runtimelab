// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs the application in Node, which has JSPI behind a flag before Node 25.
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";

const flags = typeof WebAssembly.Suspending === "function" ? [] : ["--experimental-wasm-jspi"];
const { status } = spawnSync(process.execPath, [...flags, fileURLToPath(new URL("./SmokeTestJspi.js", import.meta.url))], { stdio: "inherit" });
process.exit(status ?? 1);
