// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Calls the "fetch" handler of "worker.mjs" the way the Workers runtime would, from Node.
import { createServer } from 'node:http'
import worker from './worker.mjs'

const server = createServer((req, res) => res.end("x".repeat(1234)));
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
const upstream = `http://127.0.0.1:${server.address().port}/data`;

let ok = true;
const hello = await (await worker.fetch(new Request("https://example.test/"))).text();
console.log(hello);
ok &&= hello === "Hello from .NET";

const start = performance.now();
const summary = await (await worker.fetch(new Request(`https://example.test/fetch?url=${encodeURIComponent(upstream)}`))).text();
console.log(summary, `${(performance.now() - start).toFixed(1)} ms`);
ok &&= JSON.parse(summary).Length === 1234;

server.close();
console.log(ok ? "PASSED" : "FAILED");
process.exit(ok ? 100 : 1);
