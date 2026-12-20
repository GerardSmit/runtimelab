# Running the package smoke test on consoles

[PackageSmoke.csproj](PackageSmoke.csproj) links the [package test used by WebAssembly](../../pipelines/runtimelab/smoke-test/Program.cs).
The console host calls its async Main through an unmanaged entry point.
The shared assertions exercise generics, LINQ, exception filters and finally,
source-generated JSON, async continuations, timers, cancellation and GC.
The embedded build uses static linking and invariant globalization. It skips
desktop dynamic loading and culture checks, browser thread restrictions and
compression (the SDK lacks System.IO.Compression.Native).

See [GameLoop](tests/GameLoop/README.md) for the DS and Old 3DS RAM and GC stress benchmark.

See [Footprint](tests/Footprint/README.md) for 3DS size profiles, code generation and memory measurements.

See [Concurrency](tests/Concurrency/README.md) for async, threading and GC measurements,
and [Coprocessor](tests/Coprocessor/README.md) for the standalone offload experiment.

## Build

Run from the repository root with .NET 11. Use a console-enabled LLVM32 ILC,
the corresponding [embedded SDK](../build-embedded-sdk.sh) and the target's
native toolchain. Set ILC to the compiler executable or ilc.dll and SDK to
the aotsdk directory if outside the default layout. PSP also needs PSP_O32.
For DS source `eng/embedded/nds/profile.sh min` before building the SDK.
The DS host uses a 960 KiB window, 16 KiB main stack and an expanded ARM9
load region in a local copy of Calico's linker script.

See [code overlays](../overlays/README.md) to check a DS memory budget,
plan banks or stream selected methods from storage (NitroFS on the DS).

```bash
smoke=eng/embedded/package-smoke
dotnet build "$smoke/PackageSmoke.csproj" -c Release \
    -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false \
    --artifacts-path artifacts/package-smoke
target=horizon
export OUT="$PWD/artifacts/package-smoke/$target"
bash "$smoke/compile.sh" "$target" artifacts/package-smoke/bin/PackageSmoke/release/PackageSmoke.dll
bash "$smoke/link.sh" "$target"
```

Use nds, horizon, gamecube, wii, wiiu, psp or vita. The compile and link
steps may run on separate hosts. Transfer the object files and app.results.txt
together. For a runtime-only SDK supply both reference sets explicitly after
the managed DLL, e.g. `"-r:$private/*.dll" "-r:$framework/*.dll"`.
Use target-endian CoreLib, TypeLoader, Reflection.Execution and StackTraceMetadata
in the private directory. Exclude CoreLib from the framework directory.

Boot the packaged file from OUT. A final PackageSmoke 100 confirms success.
A running emulator or a successful link alone cannot confirm a pass.
Stage -2 means startup. Stages 1-4 cover runtime checks, LINQ, exceptions and
JSON. Stages 40 and 41 follow serialization and deserialization. Stages 5-9
precede Yield, Delay, Run, cancellation and waiting for finalizers.
For PSP and Vita read the emulator's stdout or ClibPrintf log.
The host ends its output with `PackageSmoke exit <code>`.

## Emulator tests

[Hello](tests/Hello/Hello.cs) checks console output, exceptions, the GC,
generics, interface dispatch, strings, Int64 math and P/Invoke. For consoles
with an emulator runner in [eng/embedded/emulator](../emulator) (the DS, with
melonDS), one command builds, links and runs the tests that the runner lists
and checks for exit code 100. On the DS that is Hello, linked with a 1152 KiB
window (`emulator_link` in the runner); PackageSmoke does not fit in the DS
RAM with its threads yet (#571). It needs the same ILC, SDK and console toolchain as above,
Xvfb, and the system packages that `emulator_packages` in the runner lists.
CI runs it after the SDK build.

```bash
export ILC=/path/to/ilc SDK=/path/to/aotsdk
bash eng/embedded/emulator/test-smoke.sh nds
```

The DS host copies its standard output to the no$gba debug port, which melonDS
prints on its own standard output. libnds already sends the standard error
there. `run.sh` fails a test on another exit code, when the DS powers off, and
after a timeout (`EMULATOR_TIMEOUT`, 300 seconds by default).

## Instruction validation

The link script runs [validate-instructions.py](../validate-instructions.py)
before packaging. It requires Python 3 and the console SDK's GNU objdump on
PATH. Each build writes `app.isa.json` with counts and a representative
location for each finding. A nonzero exit stops packaging. To repeat a scan
from the repository root with the same SDK environment, use the original
output directory and ILC partition list.

~~~bash
objects=()
while IFS= read -r file; do objects+=("$OUT/${file##*/}"); done < "$OUT/app.results.txt"
python3 eng/embedded/validate-instructions.py --json "$OUT/app.isa.json" \
    "$target" "${objects[@]}" "$OUT/app.elf"
~~~

The supported profiles are `nds`, `nds-service` (ARM7), `horizon`, `vita`,
`psp`, `gamecube`, `wii` and `wiiu`. The DS coprocessor link checks the
service and main images separately. Use `--objdump` to specify the SDK tool
by path. The validator checks ELF architecture and byte order, uses ARM
mapping symbols to distinguish data from code, and checks optional
extensions that GNU disassemblers can accept on older CPUs. For PowerPC
it rechecks unknown words against the broader instruction set. Wii U uses
the Broadway subset supported by the toolchain.

Keep the matching GNU linker map next to each ELF. For DS, GameCube and
Wii the validator compares the address and bytes of apparent unknown
instructions against linker fill records. It also checks the section,
entry point and length of libogc exception vector headers. Without the
map these words remain unclassified.

DS and 3DS links run [specialize-arm-unwind.py](specialize-arm-unwind.py)
before validation. devkitARM puts core register restoration, VFP and WMMX
helpers in the same libgcc input section. The script checks the archive
member, symbols and exact instructions before replacing unsupported
register transfers with a PC-relative branch to abort. Invalid unwind
descriptors that request absent registers therefore fail explicitly. The
3DS retains VFP D0–D15. No installed SDK files are changed.

Known incompatibilities fail the build, including unsupported instructions
inside unwind helpers. Unclassified encodings produce warnings. Set
`ISA_STRICT=ON` when linking or use `--strict` to make warnings fatal.
Set `CEMU_26=ON` on Wii U or pass `--cemu-2.6` to also reject crnand for
that emulator revision.

A clean scan does not prove execution safety. Disassemblers can accept
optional instructions, opcode spaces overlap and the scan does not establish
reachability, privilege level, coprocessor state or correct emulation. Keep
the emulator and hardware tests.

## NativeAOT SmokeTests

Run each project in its own output directory. The test build imports a
diagnostic Console adapter for projects that otherwise pull in Unix terminal
APIs. It retains the original test entry point and assertions. UnitTests
requires ILASM and the matching order.txt. The build embeds portable symbols.

```bash
name=WasmSimd
bash "$smoke/tests/build.sh" "$name"
export SMOKE_EXE=ON OUT="$PWD/artifacts/package-smoke/$name/$target"
export SMOKE_EXPECTED=0  # WasmSimd uses 0, the other projects normally use 100
bash "$smoke/compile.sh" "$target" "artifacts/package-smoke/tests/bin/$name/release/$name.dll"
bash "$smoke/link.sh" "$target"
unset SMOKE_EXE SMOKE_EXPECTED
```

## Emulator results

The table gives packaged bytes, including SDK startup code and any packaging
compression. The runs used target-specific private assemblies with standard
headers and .NET 11.0.1 Linux shared framework assemblies excluding CoreLib.
These are emulator results. RAM usage and physical hardware remain unverified.

| Target | Emulator | File | Bytes | Result |
| --- | --- | --- | ---: | --- |
| DS / DS Lite | melonDS | app.nds | 2,913,280 | 100 by frame 1,300 |
| 3DS | Citra | app.3dsx | 4,168,712 | 100 |
| GameCube | Dolphin | app.dol | 4,119,744 | 100 |
| Wii | Dolphin | app.dol | 4,151,040 | 100 |
| Wii U | Cemu | app.rpx | 2,917,584 | 100 |
| PSP | PPSSPP interpreter | EBOOT.PBP | 6,296,862 | 100 |
| Vita | Vita3K | app.vpk | 2,243,555 | 100 |

DS, 3DS and Wii U were rerun after the fixes. The other four rows are from
the initial run. PSP linked with a warning about single- and double-float
object flags. Vita3K ran without the firmware fonts.

The DS run uses Calico ticks, small worker stacks and one thread pool worker.
This is a low-memory test configuration. Check stack depth before using the
same sizes in an application. On Wii U, compile.sh disables LLVM condition
register bit optimizations for Cemu and the host draws after joining the worker.

### Additional 3DS tests

The 3DS host records managed diagnostics in `sdmc:/smoke.log`. Use a separate
emulator SD card for each test. A later run may overwrite this file. For
DynamicGenerics, Preinitialization, Reflection and UnitTests use New 3DS mode.
Preinitialization intentionally loops more than a billion times. Allow at
least several minutes for it and the thread stress tests. Check the managed
result on screen or the emulator log before declaring a timeout.

Run StackTraceMetadata to check the inline unwind records. Link its ELF
directly with `3dsxtool` through the usual `link.sh` step. A successful run
prints the source line for `Program.Main` in `sdmc:/smoke.log` and returns
100 after checking method names and generic frames.

For Determinism use the following in place of the ordinary compilation step.

```bash
export SMOKE_EXE=ON OUT="$PWD/artifacts/package-smoke/Determinism/horizon"
bash "$smoke/tests/determinism.sh" artifacts/package-smoke/tests/bin/Determinism/release/Determinism.dll
bash "$smoke/link.sh" horizon
```

Copy the two directories printed by the script to the emulator SD root.
The script compiles the full object set twice, once with default parallelism
and once with a single compiler thread. The managed test compares every byte.

For UnitTests set `SMOKE_THREAD_STRESS=ON` when linking to give libctru a
24 MiB native heap. The build embeds debug symbols for stack trace tests.
UnitTests allows named cultures under invariant globalization and runs
all ten groups in their original order with unchanged assertions.
Both UnitTests and DynamicGenerics limit the pool to two workers to leave
room for native stacks. DynamicGenerics still schedules all 20 tasks.
The 3DS PAL uses detached libctru threads and an individual sticky event
for each futex waiter so a wake targets the requested address.
On Horizon, an explicit GC yields to pending finalizers because the OS
does not time-slice the two threads.

| Project | 3DSX bytes | Result |
| --- | ---: | --- |
| AttributeTrimming | 2,279,712 | Passed (100) |
| WasmSimd | 1,921,036 | Passed (0) |
| Exceptions | 1,446,464 | Passed via Environment.Exit(100) |
| DynamicGenerics | 8,097,120 | 76/76 passed (100) |
| UnitTests | 4,447,568 | 10/10 groups passed (100) |
| Preinitialization | 6,741,480 | Passed (100) |
| Reflection | 5,598,848 | Passed (100) |
| Determinism | 4,179,736 | Passed (100) |
| LlvmDiagnostics | - | Desktop only. Requires child processes and EventPipe. |

WasmSimd can pass via scalar fallback. Inspect the emitted instructions to
check hardware SIMD use. The 3DS thunk pool contains four static blocks of
63 entry points each. Exhaustion returns an allocation failure.

## 3DS size builds

Set `LLVM_OPTIMIZATION=Oz` when running `compile.sh horizon`. The Horizon
backend preserves word alignment on naturally aligned managed struct
arguments passed by value. For size builds it also shares the runtime
allocation helper when a size-optimized method calls the same helper
more than once. A single allocation site keeps its inline fast path.
Methods marked `AggressiveOptimization` keep their fast paths too.

For external Clang builds using `--codegenopt:Target=armv6k-unknown-linux-gnueabihf`,
pass `--codegenopt:LlvmConsoleOz=1` to ILC as well as `-Oz` to Clang.
The ILC switch opts this triple into the Horizon alignment and allocation
rules. Use the same calling convention for every managed module.

When linking externally with devkitARM, write a linker map alongside the
ELF with the same base name (for example, `-Wl,-Map,app.map`). Run these
steps before packaging, as in [link.sh](link.sh).

```bash
python3 eng/embedded/package-smoke/specialize-arm-unwind.py horizon app.elf
python3 eng/embedded/validate-instructions.py horizon app.elf --strict
```

## Console code generation

These measurements use the same PackageSmoke input and SDK per target. The
Wii U baseline includes the Cemu condition-register workaround. The 3DS
uses the default O2 pipeline. DS uses Thumb and Oz. The numbers include
packaging and compression, so use the change in bytes within each row.

| Target | Original bytes | Block copy only | Block copy and local-exec TLS | Saved |
| --- | ---: | ---: | ---: | ---: |
| DS / DS Lite | 2,913,280 | 2,731,008 | 2,526,208 | 13.29% |
| 3DS | 4,168,712 | 4,015,652 | 3,689,252 | 11.50% |
| GameCube | 4,119,744 | 4,087,104 | — | 0.79% |
| Wii | 4,151,040 | 4,118,336 | — | 0.79% |
| Wii U | 2,917,584 | 2,897,553 | — | 0.69% |
| PSP | 6,296,862 | 6,247,846 | — | 0.78% |
| Vita | 2,243,527 | 2,233,650 | — | 0.44% |

All seven targets passed the native and bitcode checks in
[the compiler test](../test-codegen.sh). The optimized DS and 3DS packages
returned 100 in melonDS and Citra. The other five optimized packages were
linked only. The 3DS UnitTests package passed all ten groups at 4,033,604
bytes. The emulator results above describe the earlier builds.

The JSON encoder copies an 8 KiB bitmap. Lowering a direct copy to
`llvm.memmove` reduced its constructor from 183,532 to 748 bytes on DS and
154,176 to 1,040 bytes on 3DS with both changes enabled. The JIT keeps the
existing handling for GC references, volatile accesses and non-adjacent
copies. The native DS and 3DS backends can resolve TLS offsets at link time.
The other five consoles use emulated TLS. The thread pointer still comes
from `__aeabi_read_tp` on DS and 3DS.

### Block copy benchmark

Use the same ILC and reference arguments as PackageSmoke. The benchmark
provides its own unmanaged entry point. Run these commands from the repo
root with LLVM tools on PATH and repeat with `target=horizon`.

```bash
smoke=eng/embedded/package-smoke
target=nds
unset SMOKE_EXE SMOKE_EXPECTED
dotnet build "$smoke/tests/BlockCopy/BlockCopy.csproj" -c Release \
    -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false \
    --artifacts-path artifacts/package-smoke
export OUT="$PWD/artifacts/package-smoke/BlockCopy/$target"
bash "$smoke/compile.sh" "$target" artifacts/package-smoke/bin/BlockCopy/release/BlockCopy.dll
bash "$smoke/tests/BlockCopy/check.sh" "$OUT"
bash "$smoke/link.sh" "$target"
```

The check inspects managed object files for local-exec TLS relocations and
a compact copy method. The ROM checks both directions of overlap and
self-copy. It also forwards a struct from a packed field at offset one.
Each timed sample copies 512 unaligned blocks of 8 KiB. The
display shows elapsed milliseconds followed by the sample number. The
last line should read `PackageSmoke 100 0`.

| Emulator | Original ms | Optimized ms |
| --- | --- | --- |
| melonDS | 1284, 1284, 1284 | 690, 690, 690 |
| Citra | 147, 146, 147 | 141, 141, 141 |

For the timed DS comparison both hosts used a 64 KiB main stack. The
original copy faulted with 16 KiB. The optimized copy also passed on the
default 16 KiB stack. Times are guest clock readings from one boot per
configuration. On the full DS smoke test all three runs per configuration
reached success on frame 14. These measurements do not establish an
application-wide speedup or hardware timing.
