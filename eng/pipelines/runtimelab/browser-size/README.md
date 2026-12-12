# Browser download size

Tools for measuring what a NativeAOT-LLVM browser application downloads, where the bytes of
`dotnet.native.wasm` come from, and what the size levers and the host's own APIs could save. They change no
defaults and do not run in CI.

## Measuring

```powershell
. D:\naot-tools\env.ps1   # or any shell with EMSDK, DOTNET_ROOT and Node set up
pwsh eng/pipelines/runtimelab/browser-size/measure-browser-size.ps1 -Apps blazor,worker -Variants baseline,invariant,all
```

- `-Apps`: `blazor` is the Blazor project template (`../smoke-test-blazor`); `worker` is `worker-app`, a
  Workers-style request handler (hello world plus a route that calls `HttpClient` and returns JSON).
- `-Variants`: the size levers in `$Levers` of the script, for example `nodebug`, `size`
  (`OptimizationPreference=Size`), `invariant`, `invarianttz` (`InvariantTimezone`), `switches` (feature
  switches), `nostacktrace`, `noreflection` (`--reflectiondata:none`), `nojsonreflection`
  (`JsonSerializerIsReflectionEnabledByDefault=false`), `wasmopt` (`wasm-opt -Oz` on a copy of the linked
  module, which then counts as the downloaded one), `workers` (the defaults of a Cloudflare Workers
  application), `all`, and `upstream` (the same application on the runtime of the .NET SDK, for reference).
  Some levers break an application (`noreflection` and `nojsonreflection` break Blazor); the Blazor publish
  can be checked with the `run-in-browser.mjs` it contains.
- `-NoPublish` analyzes the existing publishes again.
- `-PackagesPath` defaults to the packages of this repository's build; `-WorkRoot` to
  `artifacts/naot-llvm-browser-size`.

Each run publishes with `IlcGenerateMstatFile=true`, which also makes the linker write a map of the module,
and runs `analyze-wasm-size.mjs` over the module and the map. Its output (`size.txt`, `size.json` next to each
publish) has:

- the files a browser downloads, raw and brotli (quality 11); of the ICU shards of the SDK's runtime, only
  `icudt_EFIGS.dat` is counted, which the loader picks for English;
- the module's sections;
- code per input library (managed, ICU, the runtime, the GC, libc, ...), the managed code per assembly and per
  namespace (from the ILC symbol names);
- data per input library, and the data ILC emits per kind: type structures (MethodTables), reflection
  metadata, stack trace data, frozen objects, static data blobs, runtime and reflection maps, ...

The brotli size of a part is that of its bytes compressed on their own, so the parts do not add up to the
brotli size of the module.

## Startup time

`profile-startup.mjs` loads a published browser application in a headless Chrome until a JS expression becomes
true (for example the first render) and reports where the time went:

```powershell
node eng/pipelines/runtimelab/browser-size/profile-startup.mjs --root <publish>/wwwroot --page "" `
    --ready "document.querySelector('h1')?.textContent === 'Hello, Blazor!'" `
    --wasm <publish>/wwwroot/_framework/dotnet.native.<hash>.wasm --linkmap <obj>/.../<app>.linkmap --runs 5
```

- the download of the JS files and the module (Resource Timing);
- V8's compilation of the module, on all threads: streaming validation, instantiation, the lazy compilation of
  each function on its first call, and the optimizing tier;
- the functions compiled lazily before the page was ready: count, body size and compile time per assembly or
  native library, per body size, and the slowest ones;
- the main thread's CPU time per part: the JS of the loader, the runtime's native libraries (the GC, ICU, ...),
  the managed code per assembly and namespace, class constructors. The `--linkmap` (written by a publish with
  `IlcGenerateMstatFile=true`) names the module's functions.

Options:

- `--profile false` only times the startup, without the tracing and the profiler and their overhead.
- `--warm n` measures a repeat visit: n visits before the measured one, with the files served cacheable, so
  Chrome may take the compiled code from its cache.
- `--focus <name>` reports the time below the first frame whose name contains the text: per caller (`--depth n`
  shows the n frames above it), per direct callee and per leaf.
- `--js-flags "<V8 flags>"` passes flags to V8, for example `--no-wasm-lazy-compilation` or `--liftoff-only`.
- `--dump-lazy <file>` writes the lazily compiled functions (index, body size, compile ms, name), one per line.
- `--runs`, `--top`, `--interval` (the profiler's sampling interval in microseconds).

## Prototypes: synchronous calls over promises

`run-prototypes.ps1` publishes and runs these in Node (`--experimental-wasm-jspi` on Node 24) and in a
headless Chrome (`run-in-chrome.mjs`, which serves the page cross-origin isolated), and writes `prototypes.csv`:

- `sync-over-async`: a synchronous raw deflate `Stream` over the host's `CompressionStream` and
  `DecompressionStream` (`host-compression.lib.js`), next to `DeflateStream` (zlib). `HostAsyncMode=jspi`
  links with `-sJSPI`, so the engine suspends the WebAssembly stack while the promise is pending;
  `HostAsyncMode=asyncify` links with `-sASYNCIFY`. The variants `native` and `none` measure zlib alone and
  neither.
- `threads-roundtrip`: the mechanism a threaded build uses for JS interop from other threads, in plain C:
  a worker thread proxies a call to the main thread through Emscripten's proxying queue and waits
  (`Atomics.wait`) until it ran. It measures a JS call from the main thread and from a worker, a wait for a
  promise that settles on the next turn of the main thread's event loop, and `CompressionStream` over 1 MB.
  It runs in Chrome only, since the page must be cross-origin isolated for shared memory.
