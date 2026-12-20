# HTTP benchmark Worker

A small HTTP Worker that runs as a plain JS Worker (`js-worker.mjs`) and as a NativeAOT-LLVM build (`HttpBench.csproj`,
started by `workers-entry.mjs`), to compare the size, latency, CPU time and memory of a .NET Worker. The numbers are in
`docs/using-nativeaot/workers-benchmark.md`.

| Endpoint | What it does |
| --- | --- |
| `/plaintext` | Returns a fixed string. |
| `/json` | Serializes a small object (source-generated JSON). |
| `/compute` | POST of a JSON array of 105 items (about 10 KB, `payload.mjs`). The Worker parses it, groups the items by tag with LINQ and returns a summary with some string work. |
| `/__stats` | .NET app only: the isolate's linear memory, request count, GC counts and managed heap. |

The .NET app starts the runtime in the global scope and runs each route once there, so that a new isolate's first
request costs about what any other request costs (see "Cloudflare Workers" in `browser-size.md`).

## Build the variants

`publish-variants.ps1` publishes the app from the packages of a build of this repository (`build.cmd nativeaot.packages
-a wasm -os browser -c Release`) and prints the raw and gzip size of each variant:

```powershell
./publish-variants.ps1 -Packages <repo>/artifacts/packages/Release/Shipping -Version <package version> -Out <work dir> -Dotnet <dotnet executable>
```

| Variant | Build |
| --- | --- |
| `default` | `WasmCloudflareWorkers` with its size defaults turned back off (time zones, feature switches, wasm-opt, GC layout) |
| `size` | the defaults of `WasmCloudflareWorkers`, with `OptimizationPreference=Size` |
| `marksweep` | `size` with `WasmGCMarkSweep=true` |

Each variant is published to `<work dir>/<variant>/pub`, with `workerd.capnp` and `wrangler.toml` next to the modules.

## Run it in local workerd

No Cloudflare login is needed. Install the load generator once (`npm install` in this directory) and workerd
(`npm install workerd`), then:

```
node run-bench.mjs --publish <work dir>/size/pub --workerd <path to the workerd executable>
node run-bench.mjs --js --workerd <path to the workerd executable>
```

For each endpoint the script sends 200 warm-up requests (10 connections) and then 1000 requests (20 connections) with
autocannon. It prints the client latency (p50, p90, p99) and the CPU time of the workerd process per request, then the
`/__stats` of the isolate. The load is limited by the client and its connections, so the script does not report
a throughput. `--runs 3` repeats the measured load and reports the median.
The machine's other load changes the numbers a lot: repeat the run, and compare variants measured in the same session.

## Run it on Cloudflare

This deploys Workers to the account that `wrangler whoami` shows. Use names that start with `naot-llvm-test-`:

```
cd <work dir>/size/pub
wrangler deploy --name naot-llvm-test-httpbench-size
cd <this directory>
wrangler deploy -c wrangler-js.toml                       # naot-llvm-test-httpbench-js
node run-bench.mjs --url https://naot-llvm-test-httpbench-size.<account>.workers.dev --tail naot-llvm-test-httpbench-size
```

`--tail` runs `wrangler tail --format json` during the load and reports the CPU time of the requests it saw (a sample,
not every request; the first line says how many). Without it only the client latency is reported, which includes the
network between this machine and Cloudflare. The load from one client reaches one to ten isolates, and the number
changes between runs, so the requests over 10 ms of CPU (the first requests of new isolates) say more about the time of
the run than about the build. The p50 CPU and the memory are the comparable numbers.

Delete the Workers afterwards: `wrangler delete --name naot-llvm-test-httpbench-size`.
