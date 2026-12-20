# Benchmarking compact headers

Run on x86 Linux with 4 KiB pages, Clang, Ninja, CMake, Python 3 and multilib C++ libraries. From the repository root, run

```bash
CC=clang CXX=clang++ python3 src/tests/nativeaot/Embedded/HostTests/CompactHeaders/benchmark.py \
    artifacts/obj/header-bench > headers.csv
```

The driver builds two Release versions of the 32-bit GC sample against the embedded memory window. Both use the workstation collector with concurrent collection disabled. The driver pins itself and its child processes to one logical CPU. Each sample starts a new process. For each payload it discards two warmup pairs and records twenty pairs, alternating which layout runs first.

For a smaller window, set `HEADER_WINDOW_MIB` (2 to 32), `HEADER_NODES` (1 to 50,000) and `HEADER_PAYLOADS` (comma-separated multiples of four from 4 to 252). Choose a retained list that fits the window. For example, run

```bash
HEADER_WINDOW_MIB=2 HEADER_NODES=10000 HEADER_PAYLOADS=4,12 \
    CC=clang CXX=clang++ python3 src/tests/nativeaot/Embedded/HostTests/CompactHeaders/benchmark.py \
    artifacts/obj/header-bench > headers-2m.csv
```

Each node has one reference followed by zero or more scalar fields. A strong handle keeps the list alive. The CSV records these measurements.

| Column | Meaning |
| --- | --- |
| `layout` | `NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS` build setting |
| `payload` | Bytes of fields including the next reference |
| `stride` | Byte distance between consecutive object references in a fresh allocation context |
| `live_estimate` | Change in the GC's approximate bytes in use after retaining the list (default 50,000 nodes) and collecting |
| `peak_commit` | Maximum bytes committed in the embedded window from startup through the first full collection of the list |
| `resident_window_kib` | Resident window pages in KiB from Linux mincore after the retained-list phase |
| `peak_rss_kib` | Whole-process high-water RSS through that phase, in KiB |
| `build_ns` | Construction time per retained node including allocation, linking, root updates and automatic collections |
| `walk_ns` | Time per node for 32 walks including method table checks |
| `full_gc_us` | Mean time in microseconds for eight blocking full collections requesting compaction with the list live |
| `churn_ns` | Time per node to build a million nodes, dropping the root every 512 nodes, including automatic collections |

Compare distributions across the 20 processes for each configuration. Do not equate committed bytes with physical RAM. The test window (default 32 MiB) keeps touched pages resident after logical decommit. A flat console window may require the full capacity at startup. The sample does not execute CoreLib, use monitors or compute identity hashes. Measure those separately when sizing an application.

## DS and DS Lite

Pass `-DEMBEDDED_NDS_GC_TEST=ON` to CMake for the ARM9 toolchain's 1,536 KiB window and initial segment sizes. This overrides `HEADER_WINDOW_MIB`. The normal stress test covers oversized pinned and large arrays. With `-DEMBEDDED_HEADER_BENCHMARK=ON`, CTest uses 38,000 nodes with 12 bytes of fields so that even the compact list outgrows its initial segment. Configure the benchmark once for each value of `NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS`. The driver above uses its own default memory policy.
