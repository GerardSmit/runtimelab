# NativeAOT-LLVM Wasm GC idle benchmark

This standalone branch contains the prebuilt WASI Preview 1 benchmark, worker and measurement scripts. Use [PROMPT.md](PROMPT.md) for the full instructions and reporting requirements. No SDK build, npm packages or Python packages are needed.

With Node.js 24.12.0 and Python 3.8 or newer, run the following in a fresh directory on an idle machine.

```sh
git clone --depth 1 --single-branch --branch naot-llvm/wasm-gc-idle-benchmark https://github.com/GerardSmit/runtimelab.git wasm-gc-idle
cd wasm-gc-idle
python measure.py idle 10
```

Use `python3` if needed. The runner verifies the module and host hashes, checks each simulation checksum and requires both background marking and sweeping in Worker mode. It starts 150 Node processes sequentially. Ten balanced rounds cover five modes and three workloads.

Return `idle-summary.csv`, `idle-paired.csv`, `idle.jsonl` and `idle-hashes.json`. Use a new label for each rerun. A quick check with `python measure.py smoke 1` runs all 15 combinations once.

## What is measured

Each process warms up for 1,000 updates and times 6,000. The script compares Workstation, Batch, private LowLatency, shared LowLatency with the helper detached, and shared LowLatency with the helper attached. The last two modes use the same application binary. Paired percentages compare Worker with the reference within each round. Negative values favor Worker.

Duration covers measured updates. CPU covers the full WASI start call, including warmup and validation. Linear memory is sampled from the host after validation and excludes the JS worker's own memory. Missed 60 Hz deadlines and worker job counts are totals across rounds. Job counts include warmup. Host CPU is sampled on Windows and Linux when available.

## Provenance

The applications use the scalar collectors from the [incremental branch](https://github.com/GerardSmit/runtimelab/tree/6554630b255de16307110722d47f84337a3751a6/src/coreclr/gc/wasm) and the [worker branch](https://github.com/GerardSmit/runtimelab/tree/5c720ce6dd1b6c243c33e89b20d52b41db702776/src/coreclr/gc/wasm). Both run the [same simulation](https://github.com/GerardSmit/runtimelab/tree/5c720ce6dd1b6c243c33e89b20d52b41db702776/samples/WasmGCFrameBench). They were built with the local NativeAOT-LLVM 11.0.1-servicing.26612.46 overlays and WASI SDK 33. Only DWARF debug sections were stripped from the two application binaries. The matching worker and JS files are unchanged.

The tracked binaries belong to this standalone benchmark branch. The runtime changes are reviewed separately in [#256](https://github.com/GerardSmit/runtimelab/pull/256) and [#259](https://github.com/GerardSmit/runtimelab/pull/259).
