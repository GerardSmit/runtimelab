# Frame times with the experimental Wasm collector

This headless simulation moves bouncing actors in fixed steps. Each actor emits a sprite command per frame. One sixteenth of the actors switch targets on each step, keeping another actor's sprite alive for the next 16 frames. This creates a persistent graph with changing references and a stream of short-lived render commands.

Use [NativeAOT-LLVM packages](../../docs/using-nativeaot/github-packages.md) built from a revision that includes `WasmGCFrame`. Publish once, then use the same binary for both runs. These commands are for a shell with the WASI SDK configured.

```sh
dotnet publish -c Release -r wasi-wasm -p:IlcVersion="$VERSION"
app=bin/Release/net11.0/wasi-wasm/publish/WasmGCFrameBench.wasm
wasmtime run -S http --env DOTNET_GCLatencyMode=0 "$app" 2000 6000 1000 500
wasmtime run -S http --env DOTNET_GCLatencyMode=2 "$app" 2000 6000 1000 500
```

Set `VERSION` to the exact package version. Arguments are actor count, measured frames, warmup frames and the frame GC budget in microseconds. The example uses the defaults. Repeat in alternating order and compare checksums at identical actor and frame counts.

* Frame times include simulation, command processing and one call to `WasmGCFrame`. They exclude display, real rendering and sleeps. `p999Us` is the nearest-rank 99.9th percentile. `missed60` counts updates exceeding 1/60 s.
* Slice times cover only calls reporting active or completed work. `overBudget` counts these calls taking longer than the requested budget. Allocation-time collections also affect frame times.
* `DOTNET_GCWasmMarkSweep=0` selects the Workstation baseline. The benchmark checks the selected collector and rejects unexpected slice activity.
* `gc0`, `gc1` and `gc2` are changes in `GC.CollectionCount` during measurement. Higher generations also count toward lower ones. `committedBytes` and `linearBytes` are the collector's committed bytes and total Wasm linear memory at the last recorded collection. The final explicit collection checks graph integrity after these measurements.

## Background worker comparison

Use separate SDK builds for private and shared memory. See the [worker build and host requirements](../../src/coreclr/gc/wasm/README.md#optional-background-worker). Use separate output and intermediate directories so that cached native objects from the two builds cannot mix. For Node, both executables must be WASI Preview 1 core modules.

```sh
dotnet publish -c Release -r wasi-wasm -p:IlcVersion="$PRIVATE_VERSION" \
    -p:IlcLlvmTarget=wasm32-unknown-wasip1 -p:LinkerFlavor=lld --artifacts-path artifacts/private -o private
dotnet publish -c Release -r wasi-wasm -p:IlcVersion="$WORKER_VERSION" \
    -p:WasmGCMarkSweep=true -p:WasmGCBackgroundWorker=true -p:WasmEnableThreads=false \
    --artifacts-path artifacts/shared -o shared

node run.mjs private/WasmGCFrameBench.wasm --workstation
node run.mjs private/WasmGCFrameBench.wasm --batch
node run.mjs private/WasmGCFrameBench.wasm --low-latency
node run.mjs shared/WasmGCFrameBench.wasm --low-latency
node run.mjs shared/WasmGCFrameBench.wasm --worker
```

The last two commands run the same shared-memory executable with the helper detached and attached. The runner accepts the same four numeric arguments after the mode. Try `2000 6000 1000 100` and `12000 6000 1000 500` as well. Rotate the order across runs and compare both the mean and the high percentiles.

`HOST` reports the final Wasm memory size directly and process CPU during WASI startup, warmup, measurement and validation. Use its memory figure for comparisons with Workstation, where `GCMemoryInfo.MemoryLoadBytes` may be zero. `WORKER` counts jobs including warmup. A run with zero jobs cannot demonstrate a benefit from offloading.
