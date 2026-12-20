# Cloudflare Workers HTTP benchmark

A small HTTP Worker, run as a plain JS Worker and as NativeAOT-LLVM builds, in local workerd and on Cloudflare. It shows what a .NET Worker costs in upload size, latency, CPU time per request and memory. The app, the load script and the instructions to run it on Cloudflare are in `eng/pipelines/runtimelab/workers-http-bench`. The options of the builds are in [Browser and Workers app size](browser-size.md).

Endpoints:

- `/plaintext` returns a fixed string.
- `/json` serializes a small object (source-generated JSON).
- `/compute` takes a POST of a JSON array of 105 items (about 10 KB), parses it, groups it by tag with LINQ and returns a summary with some string work.
- `/__stats` (.NET app only) returns the isolate's linear memory, request count, GC counts and managed heap.

Variants:

| Variant | Build |
| --- | --- |
| js | plain JS Worker |
| default | `WasmCloudflareWorkers` with the size defaults turned back off: time zone data, the feature switches, wasm-opt and the large GC layout. Invariant globalization stays on (see below) |
| size | the defaults of `WasmCloudflareWorkers` (wasm-opt included) and `OptimizationPreference=Size` |
| marksweep | size and `WasmGCMarkSweep=true` |

All .NET variants start the runtime in the global scope of the Worker's module and run each route once there ([Cloudflare Workers](browser-size.md#cloudflare-workers)). A Worker that does not keep ICU is the only kind that starts today: the Workers start script gives the loader an empty module for every `.wasm` file, which includes the ICU data files, so a Worker built with `InvariantGlobalization=false` stops at start with "Failed to initialize ICU data".

## Upload size

From `wrangler deploy` on the feature branch's packages (Cloudflare accepted every build, with the module as a precompiled module):

| Variant | Upload raw / gzip (KiB) | Worker startup time at deploy |
| --- | --- | --- |
| js | 1.6 / 0.8 | - |
| default | 3839 / 1281 | 80 ms |
| size | 2584 / 942 | 46 ms |
| marksweep | 2628 / 958 | 54 ms |

The startup time is one sample per variant. It includes the runtime start and the first call of each route, which run in the global scope.

## Cloudflare

From one machine with autocannon, per endpoint 200 requests of warm-up at 10 connections, then 1000 requests at 20 connections, run twice per variant (the two values in each cell are the two runs). CPU time is the `cpuTime` that `wrangler tail` reported for the measured requests, which is a sample of 3 to 70 requests per endpoint and run. The client latency includes the network from this machine. Every request returned 200 and every sampled outcome was `ok`.

| Variant | Endpoint | Client p50 / p99 (ms) | CPU p50 / p99 (ms) | Sampled requests over 10 ms CPU |
| --- | --- | --- | --- | --- |
| js | `/plaintext` | 8 / 8, 117 / 91 | 0 / 0, 0 / 0 | 0 |
| js | `/json` | 8 / 8, 184 / 126 | 0 / 0, 0 / 0 | 0 |
| js | `/compute` | 10 / 12, 221 / 131 | 0 / 0, 1 / 2 | 0 |
| default | `/plaintext` | 9 / 9, 238 / 238 | 0 / 0, 3 / 3 | 0 |
| default | `/json` | 9 / 13, 183 / 232 | 2 / 0, 3 / 4 | 0 |
| default | `/compute` | 9 / 24, 227 / 317 | 1 / 2, 6 / 11 | 1 |
| size | `/plaintext` | 7 / 7, 85 / 96 | 0 / 0, 2 / 3 | 0 |
| size | `/json` | 7 / 9, 84 / 119 | 2 / 0, 3 / 10 | 0 |
| size | `/compute` | 11 / 11, 186 / 139 | 2 / 4, 10 / 6 | 0 |
| marksweep | `/plaintext` | 8 / 7, 127 / 109 | 0 / 0, 3 / 3 | 0 |
| marksweep | `/json` | 10 / 8, 102 / 152 | 2 / 2, 2 / 3 | 0 |
| marksweep | `/compute` | 13 / 11, 325 / 168 | 1 / 3, 7 / 9 | 0 |

- A request over 10 ms of CPU is the first request of a new isolate, or `/compute` on a busy one. Only one sampled request of about 600 went over, a `/compute` at 11 ms. With the runtime started in the global scope, a new isolate's first request costs about what any other request costs (Issue #241 has the comparison with the start in the first request: 23% of the requests over 10 ms and 179 ms for the highest).
- The steady-state CPU is 0 to 4 ms per request for .NET, against 0 to 2 for JS. `/compute` costs .NET 1 to 4 ms at p50.
- The p99 latency is the network and the edge, not the Worker: the JS Worker has the same p99.

### Memory

After about 600 to 1100 requests in the isolate that answered `/__stats`:

| Variant | Linear memory | GCs (gen0 / gen1 / gen2) | Committed GC memory |
| --- | --- | --- | --- |
| default | 16.3 MB | 10 / 1 / 0 | 12.0 MB |
| size | 15.8 MB | 11 / 0 / 0 | 12.0 MB |
| marksweep | 9.0 MB | 7 / 7 / 7 | 4.3 MB |

The linear memory stays at its starting size (the limit is 128 MB). The mark-and-sweep GC halves the committed memory and collects less often at this allocation rate, but each collection is a full one.

## Local workerd

The same load against workerd on a desktop machine (Windows, workerd from npm, one process). CPU time is that of the workerd process while the 1000 requests run, divided by the requests; its resolution is about 15 ms per run, so use the three runs of one endpoint together. The numbers are from two rounds of three runs, and the machine ran other builds at the same time, so they are noisy; the values in each cell are the two rounds. JS is the second round (the first overlapped with another run on the same port).

| Variant | Endpoint | Client p50 (ms) | CPU per request (ms) |
| --- | --- | --- | --- |
| js | `/plaintext` | 7 | 0.30 |
| js | `/json` | 5 | 0.29 |
| js | `/compute` | 10 | 0.46 |
| default | `/plaintext` | 14 / 16 | 0.65 / 0.72 |
| default | `/json` | 13 / 14 | 0.57 / 0.66 |
| default | `/compute` | 30 / 28 | 1.26 / 1.27 |
| size | `/plaintext` | 15 / 16 | 0.67 / 0.70 |
| size | `/json` | 13 / 18 | 0.61 / 0.61 |
| size | `/compute` | 41 / 26 | 1.31 / 1.31 |
| marksweep | `/plaintext` | 13 / 15 | 0.55 / 0.70 |
| marksweep | `/json` | 14 / 15 | 0.65 / 0.63 |
| marksweep | `/compute` | 37 / 37 | 1.42 / 1.39 |

After 10,805 requests (390 MB allocated, 36 KB per request) in one isolate:

| Variant | Linear memory | GCs (gen0 / gen1 / gen2) | Managed heap | Committed |
| --- | --- | --- | --- | --- |
| default | 16.3 MB | 341 / 29 / 0 | 1.3 MB | 12.0 MB |
| size | 15.8 MB | 185 / 0 / 0 | 0.1 MB | 12.0 MB |
| marksweep | 9.0 MB | 124 / 124 / 124 | 3.9 MB | 4.3 MB |

- The large GC segment layout of the size defaults cuts the gen0 GCs from 341 to 185, and removes the gen1 GCs.
- The variants cost the same CPU per request within the noise. The steady-state CPU of .NET is about 2 to 3 times that of JS for these routes.
- Local workerd and Cloudflare agree on memory and on the order of the steady-state CPU.

## The first request of an I/O route

A route that does I/O (an `HttpClient` fetch) cannot run in the global scope, since Workers refuse `fetch` and timers there. Its first request in a new isolate compiles the `HttpClient` and fetch path: on Cloudflare, with the runtime started in the global scope and the hello route called there, the first `/fetch` request in an isolate cost 15 to 41 ms of CPU (median 24 ms, 11 isolates), against 2 ms for the later ones.

Calling the I/O route once in the global scope, and catching the refusal, does not work, and the Worker is not safe to deploy that way:

- The refused call is the timer that `HttpClient` sets for its timeout (the error says "setting a timeout"), not the `fetch`. The runtime has one timer for all .NET timers, and most likely it stays marked as set although Workers refused to set it. Every later request to the I/O route is then cancelled as hung (HTTP 500, error code 1101), on a new deployment as well. The hello route keeps working.
- With the timeout turned off (`HttpClient.Timeout = Timeout.InfiniteTimeSpan`) and the call awaited in the global scope, `wrangler deploy` fails its validation ("Use of top-level await in a synchronously required module is restricted to promises that are resolved synchronously"). Not awaiting the call deploys, but every later request to the route is cancelled as hung as well.

So only call routes that do no I/O and set no timers in the global scope. A route with I/O keeps the cost of its first request in each isolate (about 25 ms of CPU, which is over the 10 ms of the Free plan).

## Earlier numbers, before the global-scope start

The first benchmark run on Cloudflare started the runtime in the first request of each isolate, with two or three runs per variant (CPU time from `wrangler tail`, a sample of 150 to 500 requests per run):

| Variant | Upload raw / gzip (KiB) | Worker startup time |
| --- | --- | --- |
| js | 1.7 / 0.8 | - |
| default (ICU, time zones and feature switches on) | 7083 / 2383 | 25 ms |
| size | 2759 / 954 | 24 ms |
| size and wasm-opt | 2625 / 934 | 24 ms |
| size and mark-and-sweep | 2799 / 969 | 11 ms |

| Variant | Endpoint | CPU p50 / p90 / p99 (ms) | Requests over 10 ms | workerd CPU per request (ms) |
| --- | --- | --- | --- | --- |
| js | `/plaintext` | 0 / 0 / 1 | 0% | 0.38 |
| js | `/json` | 0 / 0 / 2 | 0% | 0.37 |
| js | `/compute` | 0 / 1 / 3 | 0% | 0.51 |
| default | `/plaintext` | 0 / 1 / 93 | 7% | 0.80 |
| default | `/json` | 0 / 13 / 105 | 13% | 0.48 |
| default | `/compute` | 2 / 36 / 124 | 21% | 1.52 |
| size | `/plaintext` | 0 / 60 / 108 | 29% | 1.30 |
| size | `/json` | 1 / 82 / 141 | 48% | 0.83 |
| size | `/compute` | 3 / 64 / 175 | 38% | 1.68 |
| size and wasm-opt | `/plaintext` | 0 / 62 / 107 | 42% | 0.93 |
| size and wasm-opt | `/json` | 45 / 94 / 148 | 63% | 1.05 |
| size and wasm-opt | `/compute` | 15 / 81 / 170 | 60% | 1.56 |
| size and mark-and-sweep | `/plaintext` | 0 / 29 / 81 | 11% | 0.53 |
| size and mark-and-sweep | `/json` | 0 / 69 / 113 | 35% | 0.45 |
| size and mark-and-sweep | `/compute` | 4 / 62 / 107 | 37% | 1.39 |

The requests over 10 ms in that run were the first requests of new isolates, each of which started the runtime (40 to 190 ms of CPU). They compared the time of the run more than the builds. The global-scope start removes them, and its comparison is in the table of [Cloudflare Workers](browser-size.md#cloudflare-workers).

## Reproducing

See `eng/pipelines/runtimelab/workers-http-bench/README.md`: `publish-variants.ps1` builds the variants from locally built packages, `run-bench.mjs` runs the load in local workerd (no Cloudflare login) or against a deployed Worker, and the README lists the `wrangler deploy` commands for Workers named `naot-llvm-test-*`.
