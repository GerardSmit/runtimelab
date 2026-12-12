# GC workloads for WebAssembly

Small workloads for comparing garbage collector setups of NativeAOT-LLVM on WASI and in the browser.
Each run prints one `RESULT key=value ...` line (and `INFO` lines for workload-specific numbers).

| Workload | What it does | What to look at |
| --- | --- | --- |
| `hello` | Nothing: startup only | `sbrk_kb`: linear memory used at startup |
| `alloc` | Binary trees and string building, ~1 GB of short-lived objects | GC count, total pause, CPU time |
| `frag` | A cache of 4096 objects of mixed sizes (including LOH arrays), replaced at random | committed, fragmented and linear memory against the live data (`live_kb`) |
| `retention` | Drops a 4 MB graph that a stale shadow stack slot, or an integer that looks like its address, still refers to | `retained_stale_slot`, `retained_integer` (out of 10) |
| `ui` | A UI-like tree of 1000 rows re-rendered and diffed 200 times next to a large dictionary | GC count, pauses |
| `pins` | Deep recursion that holds objects on the shadow stack while allocating | pinned objects per GC |

`run-gc-bench.ps1` (next to this folder) publishes the workloads against the packages of the build and
runs them:

```powershell
.\eng\pipelines\runtimelab\run-gc-bench.ps1 -TargetOS wasi -Label default -Repeat 3
.\eng\pipelines\runtimelab\run-gc-bench.ps1 -TargetOS wasi -Label seg-4m -PublishArgs "-p:GcOptions=GCSegmentSize=400000"
```

GC settings are compiled into the application with `-p:GcOptions=Name=hexvalue+Name=hexvalue`, which works
the same on WASI and in the browser. The CSV goes to `artifacts/naot-llvm-gc-bench`. The CPU time of the host
process is measured outside of the module; WASI modules are compiled ahead of time so that it excludes
compiling the module.

`DOTNET_WasmGcRootStats=1` (WASI: `--env`) makes the runtime print how the words of the shadow stack were
classified by the conservative scan at exit (`GCROOTSTATS ...`).

`gc-bench-blazor` is a Blazor application with a grid page that re-renders a 2000-row table 50 times;
`measure-in-browser.mjs` serves it, drives it in a headless Chrome and reports the WebAssembly memory and JS
heap after startup and after the grid.

`gc-bench-workers` (`-App workers`) is a JSON API on Cloudflare Workers. `run-in-workerd.mjs` serves it in
workerd ("npm install workerd"; `WORKERD` names the binary) and sends 10000 requests to one isolate (times
`-Scale`), printing the linear memory every 1000 requests and, at the end, the time each request spent in .NET
and the GC numbers. workerd rounds the clock to whole milliseconds, so the mean time is the most precise. With
`GCBENCH_URL` set it drives a deployed Worker instead (see its `wrangler.toml`); the clock doesn't advance there,
so take the CPU time from `wrangler tail`.

`run-gc-tests.ps1` runs the tests of `src/tests/GC` built for WASI, with settings such as heap verification
(`-Environment DOTNET_HeapVerify=1`).
