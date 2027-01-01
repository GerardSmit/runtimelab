# The NativeAOT-LLVM embedded platforms

To make an app for one of these consoles, follow [Making an app for a console](../../../using-nativeaot/consoles.md). This document is for people who work on the runtime of the consoles.

The embedded platform family is the systems that the NativeAOT-LLVM runtime supports without an operating system that the Unix code of the runtime can run on: no virtual memory, no signals, no dynamic linker and no procfs, on newlib or a similar C library. A single static image runs on one to a few cores. Today the family is the Nintendo DS and DS Lite, the Nintendo 3DS, the Nintendo Switch, the PS Vita, the PSP, the GameCube, the Wii and the Wii U. A bare-metal or RTOS board has the same profile and would join it.

Each platform has a document that says how to build its SDK:

- [Nintendo DS and DS Lite](nativeaot-llvm-nds.md)
- [Horizon (Nintendo 3DS)](nativeaot-llvm-horizon.md)
- [Nintendo Switch](nativeaot-llvm-switch.md)
- [PS Vita](nativeaot-llvm-vita.md)
- [Windows CE](nativeaot-llvm-wince.md)
- [PSP](nativeaot-llvm-psp.md)
- [Wii and GameCube](nativeaot-llvm-wii.md)
- [Wii U](nativeaot-llvm-wiiu.md)

This document is about what they share.

## Downloads

A release has the SDK of each platform that CI builds, which excludes the Switch, as `nativeaot-llvm-sdk-<os>-<version>.tar.gz`, with the runtime and the managed libraries. Use it with the compiler (ILC) of the packages of the same release, and follow "Compile and link an application" in the platform's document. The platform's own toolchain (devkitPro, VitaSDK or pspdev) is still needed, and the PSP also needs the [o32 sysroot](nativeaot-llvm-psp.md), which has the `ExpandI64Shifts` pass plugin.

## Layout

The family is `TARGET_EMBEDDED` and a folder `embedded` in each component, in the way of `wasm`. What is specific to one platform is in a subfolder named after its OS (`nds`, `horizon`, `psp`, `switch`, `vita`, `wii`, `wiiu`, `wince`). The build uses `CLR_CMAKE_TARGET_OS` unless the toolchain selects a shared source folder through `NAOT_EMBEDDED_PLATFORM_DIR`. GameCube shares the Wii sources. Wii U shares the GC layer through `NAOT_EMBEDDED_GC_DIR`.

| Folder | What it holds |
| --- | --- |
| `src/coreclr/gc/embedded` | The GC OS interface (`gcenv.embedded.cpp`), the memory window (`embeddedwindow.cpp`) and the platform interface that each OS implements (`embeddedplatform.h`). `embeddedarch.h` gives the runtime the ARM model on a 32-bit CPU that is not ARM. |
| `src/coreclr/nativeaot/Runtime/embedded` | The part of the PAL that replaces the mmap-based parts of `PalUnix.cpp` (`PalEmbedded.cpp`), and its hooks (`PalEmbedded.h`). |
| `src/native/minipal/embedded` | The parts of minipal that differ: the process-wide memory barrier, thread identifiers and atomics. |
| `src/native/libs/System.Native/embedded` | The part of System.Native that the managed libraries use. Everything else is missing, so that an unsupported API fails to link. |
| `eng/native/embedded` | The CMake toolchain file of each platform. |
| `eng/embedded` | The SDK script (`build-embedded-sdk.sh`), the `env.sh` of each platform, the host tests (`run-host-tests.sh`) and what a platform needs to build its SDK. |
| `src/tests/nativeaot/Embedded` | The host tests of the OS layer and the smoke tests that run on a device or an emulator. |

`eng/native/configureembedded.cmake` defines `CLR_CMAKE_TARGET_EMBEDDED` for an OS that has a toolchain file in `eng/native/embedded`, and `TARGET_EMBEDDED` and `TARGET_<OS>` for the compiler. It builds the runtime with the ARM64 model where the toolchain file sets `CMAKE_SYSTEM_PROCESSOR` to `aarch64`, for managed code compiled for linux-arm64, and with the ARM model everywhere else, for linux-arm or armeb.

## What selects the code

- A property that the configuration of the build can detect is a `HAVE_*` switch of the component, as in the Unix code. The runtime has `HAVE_SYS_MMAN_H`, `HAVE_DLFCN_H`, `HAVE_DLADDR` and `HAVE_PTHREAD_CONDATTR_SETCLOCK` in `nativeaot/Runtime/unix/config.h.in`, and minipal has `HAVE_RESOURCE_H`.
- What the family lacks as a whole, such as signals, a GC window that is memory taken at startup, or the thread-local destructors, is `TARGET_EMBEDDED`. What one OS does is `TARGET_<OS>`, in its subfolder.
- A policy that nothing can detect is a `FEATURE_*` define. The only one is `FEATURE_SMALL_GC_SEGMENTS`, which a toolchain file asks for with `NAOT_EMBEDDED_SMALL_GC_SEGMENTS`. The family does not set `FEATURE_PERFTRACING` and `FEATURE_EVENT_TRACE`.

The compiler cannot run programs for the platform, and the SDKs declare functions that they do not implement. `eng/native/tryrun.embedded.cmake`, which `gen-buildsys.sh` passes to CMake, answers the checks for the whole family: no mmap, no dynamic linker, no resource limits, no process-wide barrier and no procfs. The toolchain file answers what differs per platform: `HAVE_PTHREAD_CONDATTR_SETCLOCK` is 1 where the pthreads wait on the clock that the condition was given (Horizon, the Switch, Wii, GameCube and Wii U), and 0 where they always wait on `CLOCK_REALTIME` (pthread-embedded, which the Vita and the PSP use). Where it is 0, the runtime and System.Native measure the deadlines of their conditions on `CLOCK_REALTIME`.

## Contract

`embeddedplatform.h` lists what each platform implements. A platform that misses a function fails to link. In particular:

- **The memory window.** The embedded platforms cannot reserve address space without backing it. The GC, the PAL and System.Native share a window where reserving only marks pages as taken. `EmbeddedPlatformInitializeWindow` finds the window, or allocates it at startup. `EmbeddedPlatformMapPages` maps and unmaps pages. A platform that cannot map memory at a chosen address allocates the whole window at startup (a flat window), sized with `EmbeddedGetFlatWindowSize`. Its `EmbeddedPlatformMapPages` does nothing, and it reports commit values with `EmbeddedGetWindowCommitValues`.
- **Yielding.** The embedded platforms schedule strictly by priority, and a zero sleep or `sched_yield` only lets threads of the same priority run. `EmbeddedPlatformYield` must let every lower priority run, usually with a 1 ms sleep. The GC and `PalSwitchToThread` yield through it.
- **Threads.** Most embedded platforms do not run the destructors of thread locals. System.Native and the runtime detach the threads that they create when they return. A thread that the host creates must not exit after it has run managed code, except where the platform hooks its exit (Wii, GameCube and Wii U) or the host makes the destructors run in the right order (the Switch).

## Compact object headers

All seven 32-bit embedded targets support experimental compact headers. The default is `OFF`. To opt in for a Wii U build, for example, run

```bash
export NAOT_EMBEDDED_COMPACT_OBJECT_HEADERS=ON
eng/embedded/build-embedded-sdk.sh wiiu --runtime-only
eng/embedded/build-embedded-sdk.sh wiiu --managed-only
```

Run the managed build commands printed by the SDK script if the libraries need rebuilding, then repeat the last command. Keep the environment variable set for both steps. The commands pass `/p:NativeAotLlvmCompactObjectHeaders=ON` and select the generated offsets for that runtime. Rebuild ILC and the LLVM32 JIT together. Use the console profiles below. ILC detects the layout in CoreLib and emits a reference to the matching runtime symbol. Rebuild all managed objects when switching layouts.

With `FEATURE_COMPACT_OBJECT_HEADERS`, the method table is the first word of each ordinary heap allocation. A one-int class occupies 8 bytes and a two-int class occupies 12 bytes before any extra alignment. The runtime keeps 32-bit references, field offsets, logical EEType base sizes and frozen objects unchanged. Finalizable objects keep a word at the end for the finalizer flag. The nonconcurrent collector uses a method table tag for pinning and encodes short gaps in the relocation tree.

For fixed-size allocations with a known concrete type, ILC passes the physical allocation size to the LLVM helper inliner. Dynamic types still read the EEType. The collector skips the frozen-window check for objects from the mark queue and collected plugs.

Identity hashes and monitors share a sparse table of dependent handles. A hash alone does not allocate a lock. Lookups validate cached indices and address buckets against the handle target. The first miss after a GC rebuilds the index under the table lock and releases dead handles. This costs time proportional to the table population. The backing arrays retain their capacity. Measure peak memory and contention for the application before enabling this option.

### Flat window budgets

The toolchain files in `eng/native/embedded` set the following defaults for both header layouts. All sizes are in KiB.

| Platform | Initial SOH | Initial LOH | Initial POH | SOH growth | Window |
| --- | ---: | ---: | ---: | ---: | ---: |
| DS and DS Lite | 512 | 128 | 128 | 256 | 1,536 |
| GameCube | 2,048 | 1,024 | 1,024 | 2,048 | 6,144 |
| PSP | 2,048 | 1,024 | 1,024 | 2,048 | 8,192 |
| Wii | 2,048 | 1,024 | 1,024 | 2,048 | 16,384 |
| Wii U | 2,048 | 1,024 | 1,024 | 2,048 | 131,072 |

The CMake cache entries are `NAOT_EMBEDDED_GC_SOH_SIZE_KB`, `NAOT_EMBEDDED_GC_LOH_SIZE_KB`, `NAOT_EMBEDDED_GC_POH_SIZE_KB`, `NAOT_EMBEDDED_GC_GROWTH_SIZE_KB` and `NAOT_EMBEDDED_GC_WINDOW_SIZE_KB`. Use a fresh build directory after changing toolchain defaults. Explicit runtime segment settings and the host's `_nativeaot_memory_size` override their respective defaults. The collector requests a larger SOH segment if the survivors and minimum nursery budget would not fit in the growth segment. The host test without a profile still sizes segments from the window. Horizon and Vita retain their existing memory policies.

The three initial segments share the window with the runtime, handle tables and other native users. A flat window takes its entire capacity at startup. Budget for executable code, stacks and the platform heap separately.

To run the 32-bit collector test on x86 Linux with Clang and multilib C++ libraries, run

```bash
CC=clang CXX=clang++ cmake -G Ninja -S src/tests/nativeaot/Embedded/HostTests/CompactHeaders \
  -B artifacts/obj/compact-headers -DCMAKE_BUILD_TYPE=Release
cmake --build artifacts/obj/compact-headers
ctest --test-dir artifacts/obj/compact-headers --output-on-failure
```

This test uses the embedded memory window and workstation collector. The [layout benchmark](../../../../src/tests/nativeaot/Embedded/HostTests/CompactHeaders/README.md) compares their memory use and timings with compact headers enabled and disabled. The [managed smoke tests](../../../../src/tests/nativeaot/Embedded/Smoke/README.md) exercise identity hashes and monitor recursion on the target.

## Console object output

Build ILC and the LLVM32 JIT together with LLVM's ARM, Mips and PowerPC backends enabled. Use the [Horizon application options](nativeaot-llvm-horizon.md#compile-and-link-an-application) with the architecture and console from this table. Keep the SDK's managed library build architecture and offsets unchanged.

| `--codegenopt:LlvmConsole=` | `--targetarch:` | LLVM CPU and ABI |
| --- | --- | --- |
| `gamecube`, `wii`, `wiiu` | `powerpc` | 750, big-endian EABI |
| `psp` | `mipsel` | MIPS II, o32, single-float |
| `nds` | `arm` | ARM946E-S, ARMv5TE, soft-float |
| `horizon` | `arm` | ARM11 MPCore, hard-float |
| `vita` | `arm` | Cortex-A9, Thumb-2, hard-float |
| `wince` | `arm` | ARM920T (ARMv4T), ARM instructions, soft-float |

Use `--codegenopt:ObjectWriter=native -o:app.o` for direct ELF output. The linker inputs are the method and data objects listed in `app.results.txt`. The empty `app.o` is a build marker. To stage the objects for the link examples, start with an empty `managed/` directory and run

```bash
mkdir -p managed
while IFS= read -r object; do cp -- "$object" managed/; done < app.results.txt
```

Omit the writer option for target-specific LLVM bitcode. Use matching CPU, floating-point, TLS and ABI options when compiling it externally. PSP bitcode also needs the SDK shift pass. The native writer runs this pass itself.

PowerPC native entry points and P/Invokes returning 3-, 5-, 6- or 7-byte structs require exact-width integer results that ILC cannot yet represent. Pass these results by pointer.

## SIMD

The LLVM JIT imports selected `Vector128<T>` and 16-byte `Vector<T>` operators. ARM11 uses LLVM packed arithmetic intrinsics and Vita uses LLVM vectors. PSP calls minipal helpers for VFPU arithmetic.

On PowerPC, optimized native builds can combine two vector loads, up to five float add, subtract or multiply operations, and a store into one paired-single sequence. Both input vectors are read before either half of the result is written, so buffers may overlap. The generated code checks for four-byte alignment and uses ordinary LLVM arithmetic for unaligned addresses and unmatched expressions. Size-optimized `LlvmConsoleOz` builds keep the shared minipal helpers.

| Target | Instructions | Operations |
| --- | --- | --- |
| `wii`, `gamecube`, `wiiu` | PowerPC paired singles | Float add, subtract and multiply in two pairs |
| `psp` | Allegrex VFPU | Float add, subtract and multiply in four lanes |
| `vita` | NEON | Add, subtract and multiply on floats and signed or unsigned 8-, 16- and 32-bit integers |
| `horizon` | ARM11 packed arithmetic | Wrapping add and subtract on signed or unsigned bytes and halfwords |

Floating-point behavior follows the console vector unit, including its treatment of subnormals. On PowerPC keep GQR0 in its default float format. On PSP the PAL enables VFPU context switching for each attached thread. Native callers must treat C000 and C010 as scratch across managed calls. The helpers have call overhead and have not been benchmarked on hardware.

Run the [managed smoke tests](../../../../src/tests/nativeaot/Embedded/Smoke/README.md) to check lane order, wraparound and fallback behavior. The PowerPC link test also checks the executable for paired-single instructions.

## Adding a platform

1. Add `eng/native/embedded/<os>.toolchain.cmake` with the compiler, the sysroot and the flags, and the answer for `HAVE_PTHREAD_CONDATTR_SETCLOCK`. Set `NAOT_EMBEDDED_SMALL_GC_SEGMENTS` if the memory of the GC is a few MB.
2. Implement every function of `embeddedplatform.h` in `src/coreclr/gc/embedded/<os>`, the hooks of `PalEmbedded.h` in `src/coreclr/nativeaot/Runtime/embedded/<os>`, and the thread identifier of `minipalembedded.h` in `src/native/minipal/embedded/<os>`. A platform that runs managed code on several cores adds its own `barrier.c` there.
3. Add `eng/embedded/<os>/env.sh`, which checks the SDK and sets `EMBEDDED_ARCH`, `MANAGED_ARCH` and `MANAGED_RID`. With an `EMBEDDED_CI_IMAGE` in it, the build-only CI job (`.github/workflows/nativeaot-llvm-embedded.yml`) builds the runtime in that container. Its SDK job builds the managed libraries for 32-bit ARM only.

`eng/embedded/run-host-tests.sh` builds and runs the tests of the OS layer on the build machine. Nothing in CI runs on a device or an emulator.
