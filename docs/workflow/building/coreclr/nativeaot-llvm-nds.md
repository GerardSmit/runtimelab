# Nintendo DS and DS Lite

The experimental `nds` target runs managed code on the ARM9 in ordinary DS mode with 4 MiB of main RAM. Both models use the same ROM. LLVM targets the ARM946E-S with strict alignment and software floating point. ARM mode is the default. Vector operations use managed fallbacks. Calico supplies the ARM7 image.

## Build the SDK

Follow the [embedded build instructions](nativeaot-llvm-embedded.md) for the host ILC, LLVM32 JIT and managed library prerequisites. Install devkitPro's devkitARM, libnds, Calico and ndstool. From the repository root in Bash, run

```bash
export DEVKITPRO=/opt/devkitpro
export LLVM_BIN=/path/to/llvm/bin
export NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS=OFF
bash eng/embedded/build-embedded-sdk.sh nds --runtime-only
bash eng/embedded/build-embedded-sdk.sh nds --managed-only
```

If the managed libraries are missing or use different offsets, run the build commands printed by the second step and repeat it. To try compact headers, set the variable to `ON` before both steps and rebuild all managed objects. The two layouts share output paths.

## Build and run the smoke test

Use the .NET 11 SDK and a host ILC built from this checkout.

```bash
work=$(mktemp -d)
dotnet new classlib -n Probe -o "$work" --framework net11.0 --no-restore
cp src/tests/nativeaot/Embedded/Nds/Probe.cs "$work/Class1.cs"
dotnet build "$work/Probe.csproj" -c Release
export ILC=/path/to/ilc.dll
bash eng/embedded/nds/build-probe.sh "$work/bin/Release/net11.0/Probe.dll"
```

The script uses `LlvmConsole=nds` and the native object writer. It minimizes reflection and diagnostics for this test. Set `SDK` to override `artifacts/bin/coreclr/nds.arm.Release/aotsdk` or `OUT` to override `artifacts/nds/probe`. Explicit ILC references after the DLL replace the default reference list.

CI runs the package smoke tests in melonDS instead (see [Emulator tests](../../../../eng/embedded/package-smoke/README.md#emulator-tests)). Boot `probe.nds` in DS mode. A successful run displays `PASS  1024 nodes + identity` after checking the linked objects and identity hash across a forced collection while holding a lock. Keep managed calls on the ARM9 main thread. The sample requests a 64 KiB main stack.

## Memory budget

The [DS GC defaults](../../../../eng/native/embedded/nds-gc.cmake) reserve 512 KiB for small objects and 128 KiB each for large and pinned objects. The collector can use a 256 KiB growth segment when the survivors and allocation budget fit. The initial 768 KiB is **inside** the 1,536 KiB window shared with the PAL and System.Native. The platform allocates the entire window at startup.

For low-allocation games, set `NAOT_EMBEDDED_GC_SOH_SIZE_KB=256` or `128` when building the native SDK. Shrink the host’s `_nativeaot_memory_size` separately to reclaim RAM. It rounds up to 4 KiB pages. Leave room for GC bookkeeping, native allocations and any required growth. See the [GameLoop measurements](../../../../eng/embedded/package-smoke/tests/GameLoop/README.md) before choosing a budget.

Use `probe.map` and `probe.elf` to inspect the ARM9 image and zero-initialized data. The ROM also contains the ARM7 image, headers and padding. Allow separately for stacks, native allocations and the window when budgeting RAM.

## Comparing size profiles

All switches default to off. Rebuild the LLVM32 JIT and CoreLib from this checkout first. Source [profile.sh](../../../../eng/embedded/nds/profile.sh) in Bash before building the runtime and probe. This resets the previous profile's switches. With the managed inputs above already built for standard headers, run

```bash
export NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS=OFF
export NAOT_NDS_BENCHMARK=ON
for profile in base stw sweep io trim oz thumb noz nthumb lto balanced size min all; do
    (
        set -e
        source eng/embedded/nds/profile.sh "$profile"
        export OUT="$PWD/artifacts/nds/matrix/$profile"
        case "$profile" in base|trim) export NAOT_NDS_GRAPH=ON ;; esac
        bash eng/embedded/build-embedded-sdk.sh nds --runtime-only
        bash eng/embedded/build-embedded-sdk.sh nds --managed-only
        bash eng/embedded/nds/build-probe.sh "$work/bin/Release/net11.0/Probe.dll"
    ) || break
done
```

Run builds sequentially because they share the runtime output paths. LTO requires a matching `ld.lld` and LLVM archiver. It runs on the runtime's Clang translation units before the final GNU link. The GC unity object, ILC objects and devkitARM libraries remain native inputs.

### Reference results

Measured with standard object headers, LLVM 22 for managed code, Clang 19 for the runtime, devkitARM GCC 16.1 and melonDS DS in 4 MiB mode. Each individual row changes one option from `base`. The last four rows combine switches. Sizes include the ARM7 binary and ROM padding. Times exclude startup and console output. A positive time change means slower.

| Profile | Change | ROM (KiB) | ms per probe | Time change |
| --- | --- | ---: | ---: | ---: |
| base | Existing size-oriented ILC settings | 1095 | 11.106 | 0% |
| thumb | Thumb-1 for managed code | 935 | 11.074 | -0.3% |
| nthumb | Thumb-1 for native runtime and workstation GC | 1016 | 12.207 | +9.9% |
| noz | Clang `-Oz` for native runtime and workstation GC | 1023 | 11.879 | +7.0% |
| stw | Compile out background GC | 1043 | 10.989 | -1.1% |
| trim | Minimal fatal errors and no crash serialization | 1063 | 11.202 | +0.9% |
| io | Integer-only newlib formatting in the test and GC diagnostics | 1064 | 11.098 | -0.1% |
| sweep | Disable LOH compaction | 1086 | 11.248 | +1.3% |
| oz | LLVM Oz pipeline and size attributes for managed code | 1091 | 11.366 | +2.3% |
| lto | Runtime LTO | 1116 | 11.209 | +0.9% |
| balanced | thumb + stw + io | 852 | 11.018 | -0.8% |
| size | balanced + nthumb + noz + oz | 740 | 12.366 | +11.3% |
| min | size + trim + sweep | 715 | 12.597 | +13.4% |
| all | min + lto | 713 | 12.582 | +13.3% |

Start with `balanced` for DS. Choose `size` if RAM is tighter. In `min` and `all`, explicit requests for LOH compaction have no effect and large allocations may fragment the heap. The probe does not exercise LOH fragmentation. Minimal fatal errors omit rich exception text and crash information. The ILC scanner graph (`scan.dgml`) shows that both FailFast and the unhandled-exception notification can root crash serialization. Formatting still has other callers. Adding full printf calls in an application can also erase the savings of integer-only diagnostics.

### Reading timings

Use the length of `probe.nds` for ROM size. With benchmarking enabled the script links the same managed objects into a separate `benchmark.nds`. It warms up once, then prints nine Calico timer readings. Each reading covers four calls, each of which allocates 1,024 nodes, obtains an identity hash, takes a lock, forces a collection and checks the list. Divide the median by four and by the timer frequency (523,655 Hz here) to obtain seconds per call.

To generate CSV, save a raw 4 MiB main RAM dump after PASS in each output directory with a `.ram` extension. Put `arm-none-eabi-nm` on PATH and run

```bash
python3 eng/embedded/nds/report.py artifacts/nds/matrix/*/ > results.csv
```

The reporter uses the matching `benchmark.elf` to locate the samples. Two boots per profile produced identical medians in the emulator. These measurements characterize one allocation-heavy workload. Small differences may reflect code placement and emulator timing. Verify on hardware before using them to predict game performance.
