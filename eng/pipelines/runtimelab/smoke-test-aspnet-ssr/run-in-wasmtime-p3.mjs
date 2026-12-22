// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The test of "run-in-wasmtime.mjs" with a component for WASI preview 3, in the wasmtime that WASMTIME_P3 names.
process.env.ASPNETCORE_TEST_WASI_P3 = "1";
await import("./run-in-wasmtime.mjs");
