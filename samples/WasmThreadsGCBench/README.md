# GC pauses in a threaded game loop

This headless benchmark is shaped like a threaded game. The main loop ticks every 1/60 s and updates 4096 entities: it stores references into random old objects and allocates a little. Worker threads allocate short-lived garbage and keep replacing nodes of a graph of long-lived objects (about 200 MiB by default), so the old generation keeps growing and full collections run. A sampler thread records the pause of each GC.

Use [NativeAOT-LLVM packages](../../docs/using-nativeaot/github-packages.md) with the threaded runtime package. Publish once, then use the same binary for each configuration:

```sh
dotnet publish -c Release -r wasi-wasm -p:IlcVersion="$VERSION"
app=bin/Release/net11.0/wasi-wasm/publish/WasmThreadsGCBench.wasm
wasmtime run -W threads=y,shared-memory=y -S threads=y "$app" frames 200 3 30 40 1
wasmtime run -W threads=y,shared-memory=y -S threads=y --env DOTNET_gcConcurrent=0 "$app" frames 200 3 30 40 1
wasmtime run -W threads=y,shared-memory=y -S threads=y "$app" barrier 200
```

`frames` takes the size of the long-lived graph in MiB, the number of worker threads, the seconds to run, the MiB per second each worker allocates, and how many worker steps (about 1 KiB each) pass between replaced nodes.

* `frameWork` is the time the main loop spends in a frame, GC pauses included. A frame is `missed` when it ends after its tick, and `late` is by how much.
* `gen2` counts full collections, and how many of them the sampler saw run in the background or blocking. The pause percentiles cover each GC the sampler saw, `totalPause` all of them.

`barrier` times reference stores into 4096 old objects, which stay in the cache, so the cost of the write barrier shows. It reports nanoseconds per store with no GC running and while background GCs of the 200 MiB graph run.

## Results

Three interleaved rounds per configuration with wasmtime 45 on an x64 desktop, `DOTNET_PROCESSOR_COUNT=4`. "Before" is the runtime without software write watch, where every full collection blocks. The values are medians over the rounds, in milliseconds.

| Runtime | Background GC | Frames (of 1800) | Missed | Frame work p99 | Frame work max | GC pause p50 | GC pause p99 | GC pause max | Full GCs | Total pause |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Before | (not possible) | 842 | 14.2% | 16.1 | 2,197 | 1.16 | 5.9 | 2,237 | 9 blocking | 25.3 s |
| After | off | 829 | 14.0% | 17.0 | 2,355 | 1.19 | 6.5 | 2,462 | 8 blocking | 25.2 s |
| After | on | 1,740 | 13.3% | 11.4 | 28.5 | 1.51 | 5.2 | 203 | 1 background | 17.8 s |

With blocking full collections, each one stops all threads for more than two seconds, and the loop gets through fewer than half of its frames. With background GC, the full collection marks while the threads run; its longest pause is about 200 ms, and the slowest frame takes 28 ms. The workers also get further: they allocate 3.6 GiB in the 30 seconds instead of 1.9 GiB, and the heap grows to about 525 MiB instead of 345 MiB.

About 13% of the frames still miss their tick in every configuration. That comes from gen0 collections: about 370 a second at 1 to 2 ms each, as every collection scans the cards of the large old generation and runs on one thread (WebAssembly has no server GC).

Reference stores into old objects, in nanoseconds per store (medians):

| Runtime | No GC running | During a background GC |
| --- | ---: | ---: |
| Before | 12.5 | |
| After, background GC off | 13.2 | |
| After, background GC on | 13.1 | 40.9 |

Outside a background GC the barrier loads one more global, about 0.7 ns per store here. While a background GC marks, each store also issues a fence and checks the page's dirty byte, about three times the cost.
