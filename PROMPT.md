Benchmark the NativeAOT-LLVM Wasm GC background worker on this machine while it is idle. Find out whether it improves frame times enough to justify the extra CPU and memory. Run the tests and return actual numbers. Keep source files unchanged and do not commit generated results.

Use a fresh checkout of the portable benchmark branch. Skip the clone if you already have this branch in a fresh directory.

```sh
git clone --depth 1 --single-branch --branch naot-llvm/wasm-gc-idle-benchmark https://github.com/GerardSmit/runtimelab.git wasm-gc-idle
cd wasm-gc-idle
```

The checkout includes both prebuilt WASI Preview 1 applications, the matching helper, JS host and Python driver. No SDK build is needed. Only DWARF debug sections were removed from the two applications. The code and data sections match the original tests byte for byte. The source lives in samples/WasmGCFrameBench on the worker branch.

- Incremental baseline, PR #256, naot-llvm/wasm-gc-incremental at 6554630b255de16307110722d47f84337a3751a6.
- Worker, PR #259, naot-llvm/wasm-gc-background-worker at 5c720ce6dd1b6c243c33e89b20d52b41db702776.
- The worker build uses WasmGCMarkSweep=true, WasmGCBackgroundWorker=true, WasmEnableThreads=false. Both builds use the scalar collector. The JS host attaches the worker only in Worker mode.

Use Node.js 24.12.0 if possible and Python 3.8 or newer. Record OS, CPU model, physical/logical core counts, RAM, power mode, Node and Python versions. Measure background CPU for 30 seconds. Wait for builds and heavy activity to finish. Do not stop other processes. Run on AC power if applicable. Run one benchmark process at a time.

In the benchmark directory, run the following command using python3 if necessary. Leave Python assertions enabled.

    python measure.py idle 10

The driver runs 150 processes in balanced order. Each uses 1,000 warmups and 6,000 timed updates. The three workloads are 2,000 actors at 100 and 500 microseconds, and 12,000 actors at 500 microseconds. The five modes are Workstation, Batch, private LowLatency, shared LowLatency with the helper detached (SharedOnly), and shared LowLatency with the helper attached (Worker).

Check that idle.jsonl contains 150 successful runs, 10 per mode and workload. Compare the hashes in idle-hashes.json with reference-hashes.json. Expected checksums are FCF3613E for 2,000 actors and CC96E6C4 for 12,000. Confirm nonzero worker marks and sweeps on each Worker run. Report any failure or unexpected host load. The driver samples host CPU utilization on Windows and Linux. If unavailable, measure system utilization separately. Process CPU time is still reported.

For each workload, show a table with all five modes. Include median duration for 6,000 updates, mean frame time, p99, p99.9, process CPU time, final Wasm linear memory in MiB, GC pause time, budget overruns and total updates over 16.67 ms. Use endBytes for linear memory. Process CPU includes warmup and validation. Worker job counts include warmup.

Give paired median percentage changes and p99 wins out of ten for Worker against private LowLatency and SharedOnly. Compare with Batch and Workstation too. Use idle-paired.csv for within-round percentages. State which mode you recommend for each workload, and whether worker overhead or shared memory explains the differences. Flag noisy or inconclusive results. Keep every run, including outliers.

Return idle-summary.csv, idle-paired.csv, idle.jsonl and idle-hashes.json alongside your report. If you rerun, use a fresh label and keep the first results.
