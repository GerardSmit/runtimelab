# 3DS size and runtime benchmarks

Use the [package smoke prerequisites](../../README.md#build) and Python 3.10 or later.
These profiles apply to the Horizon library smoke harness, including PackageSmoke
and GameLoop. Full remains the default. Executable SmokeTests keep their stack
trace support and require Full.

| NativeAotEmbeddedProfile | LLVM default | Changes |
| --- | --- | --- |
| Full | O2 | Existing library smoke settings |
| Compact | Oz | Skip the stack trace metadata initializer, use minimal fail-fast diagnostics, small thread pool stacks and one minimum worker |
| Minimal | Oz | Compact plus LLVM function merging and mixed ARM/Thumb-1 code |

All profiles retain exception handling, GC, generic code, reflection scanning
and native interop. Library builds already disable stack traces. The Full
dependency graph still roots the StackTraceMetadata library initializer.
Neither smaller profile changes the object layout or the GC configuration.
Test deep recursion and worker stack use before adopting smaller stacks.

Minimal selects Thumb after LLVM optimization. Hot-marked methods and operations
requiring ARM features such as VFP, SIMD and atomics stay in ARM mode.
Recompile older Minimal objects with the updated LLVM JIT before packaging.
All profiles now use the same linker flags and go directly to `3dsxtool`.

## Build and compare

Run these commands from the repository root in an environment with both the
.NET 11 SDK and devkitARM. Pass explicit reference globs as extra arguments to
build.sh for a runtime-only SDK. Each workload gets a separate assembly.

~~~bash
bench=eng/embedded/package-smoke/tests/Footprint
export OUT="$PWD/artifacts/footprint"
for p in Full Compact Minimal; do
    NativeAotEmbeddedProfile=$p bash "$bench/build.sh"
    NativeAotEmbeddedProfile=$p MEASURE=ON bash "$bench/build.sh"
done
NativeAotEmbeddedProfile=Minimal LLVM_OPTIMIZATION=O2 OUT="$OUT/fast" bash "$bench/build.sh"
~~~

Alternatively set `-p:NativeAotEmbeddedProfile=Minimal` on the managed build.
Transfer the .profile beside the DLL to compile.sh. The environment variable
overrides this file. Transfer app.results.txt and the objects
to link.sh. For individual Footprint builds set FOOTPRINT=ON when linking and
pair `-p:Measure=true` with MEASURE=ON. Use LLVM_MODULES=1 to compare against
four modules and DEPENDENCY_GRAPH=ON to emit scan.dgml and compile.dgml.
Use separate output directories for different settings.

Boot each app.3dsx and check for result 100. Copy the measured build's
`sdmc:/footprint.csv` into the corresponding uninstrumented workload directory
before the next run overwrites it. Keep the uninstrumented ELF, map and 3DSX
together. For GameLoop put the decoded game.csv alongside these files.

~~~bash
python3 "$bench/report.py" "$OUT/Full/HELLO"
python3 "$bench/report.py" "$OUT/Minimal/HELLO" \
    --baseline "$OUT/Full/HELLO/size.json" --max-bytes 1048576
~~~

size.json contains byte totals and optional runtime samples. The command fails
on budget overflow, unsuccessful footprint samples or mismatched game results.
A build without CSV files only measures size. symbols.csv ranks linked input
sections, excluding discarded sections. Assembly, namespace, generic and helper
groups use ILC name heuristics and can overlap. Unwind counts the outlined
unwind blob only. Repeated bytes count exact linked code matches, without
normalizing relocations or proving that folding would be safe.

## Citra measurements

Sizes are packaged bytes without the extra measurement probes. Hello writes a
managed string through the existing console test adapter. Graphics makes 8,192
native calls to write RGB565 pixels. Game time covers 12,000 mode 3 ticks.
Timings are individual emulator observations with millisecond resolution.

| Profile | Hello | PackageSmoke | GameLoop | Game ms | Graphics ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Full | 1,145,480 | 3,672,380 | 1,154,408 | 7,813 | 5 |
| Compact | 1,008,572 | 3,577,672 | 1,016,204 | 7,836 | 10 |
| Minimal | 959,696 | 3,295,640 | 967,092 | 7,836 | 10 |
| Minimal with O2 | 964,180 | 3,320,628 | 972,896 | 7,813 | 5 |

The seven workloads include empty startup, Hello, calculator, collections,
exceptions, graphics and allocation. The allocation loop allocated 16,826,368
bytes with 102 gen 0 collections across the three default profiles. Elapsed
times were 82, 82 and 81 ms. Total GC pauses were 9,920, 9,241 and 9,247 µs.
The final forced collection for live heap measurement is outside those timings.

Memory fields are bytes. Process and GC window commit and malloc use are
sampled at report boundaries. Remaining memory reflects the last sample.
Main-thread native and shadow stack usage is sampled at out-of-line GC polls.
These samples can miss peaks and cannot establish safe stack limits.
The small benchmarks have their own host memory reservations. PackageSmoke
keeps its larger heap because it failed with a 1 MiB native heap.

A four-to-one module change saved 9,052 bytes on Full PackageSmoke at O2.
ILC method body folding and the machine outliner gave no further reduction in
their trials. Full PackageSmoke had 923,384 estimated generic code bytes but
only 3,028 exactly repeated bytes across all managed code. Disabling reflection
broke PackageSmoke. The profiles keep the existing generic ABI and reflection.
