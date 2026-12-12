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
* `gc0`, `gc1` and `gc2` are changes in `GC.CollectionCount` during measurement. Higher generations also count toward lower ones. `committedBytes` and `linearBytes` are the collector's committed bytes and total Wasm linear memory at the last recorded collection. The final explicit collection checks graph integrity after these measurements.
