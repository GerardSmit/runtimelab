// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Starts the application in Node.js on the server of the JS host, serves it with the "http" module of Node.js, and
// checks the routes through it, and through the Fetch API handler called directly.
import { createServer } from "node:http";
import { dotnet } from "./dotnet.js";
import { createFetchHandler, createNodeRequestListener, serverAssembly } from "./dotnet.aspnetcore.js";
import { checkRoutes } from "./check-routes.mjs";

// The application does not configure a place for its data protection keys, which it has to tell.
const errors = [];
const writeError = console.error;
console.error = (...args) => { errors.push(args.join(" ")); writeError(...args); };

const { runMain, getAssemblyExports } = await dotnet.withMainAssembly("AspNetSsrSmokeTest").create();
await runMain("AspNetSsrSmokeTest", []);
const exports = await getAssemblyExports(serverAssembly);

const server = createServer(createNodeRequestListener(exports));
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
const base = `http://127.0.0.1:${server.address().port}`;

console.log("Node.js http server:");
let ok = await checkRoutes((path, init) => fetch(base + path, init));
server.close();

console.log("Fetch API handler:");
const handle = createFetchHandler(exports);
ok = await checkRoutes((path, init) => handle(new Request(`http://localhost${path}`, init)), { exactChunks: true }) && ok;

const warnings = errors.filter(error => error.includes("data protection key is only in memory")).length;
if (warnings !== 1) { console.log(`Failed: ${warnings} warnings about the data protection key`); ok = false; }

console.log(ok ? "PASSED" : "FAILED");
process.exit(ok ? 100 : 1);
