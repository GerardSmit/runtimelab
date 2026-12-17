# Building the NativeAOT-LLVM runtime for the PSP

The PSP has one Allegrex core (MIPS II with Allegrex extensions and a single-precision FPU) and 24 MB of memory for applications, 52 MB on the later models when `PARAM.SFO` sets `MEMSIZE`. ILC compiles the managed code as it would for linux-arm. clang then compiles the bitcode for o32 MIPS, and pspdev links it with the PSP runtime into an `EBOOT.PBP`.

The runtime is the one of [Horizon](nativeaot-llvm-horizon.md): the workstation GC without concurrent collections, the portable helpers and emulated exception handling, on the shared embedded platform OS layer (`src/coreclr/gc/embedded`, `src/coreclr/nativeaot/Runtime/embedded`, `src/native/minipal/embedded` and `src/native/libs/System.Native/embedded`). What is specific to the PSP is in the `psp` directories of those: the memory window and the thread functions (`gc/embedded/psp/gcenv.psp.cpp`), the stack bounds (`Runtime/embedded/psp/PalPsp.cpp`) and the thread id (`minipal/embedded/psp/thread.c`). The CMake toolchain file is `eng/native/embedded/psp.toolchain.cmake`. The managed libraries are the linux-arm ones, built with the LLVM flavor.

## ARM code on MIPS

The managed code depends on the target for its layouts, and ARM and o32 MIPS lay out data the same way: 32-bit little-endian pointers, and 8-byte alignment for 64-bit integers and doubles. The bitcode of ILC has no ARM-specific attributes or intrinsics, so clang compiles it for MIPS as it is. The runtime is built with the ARM definitions (`HOST_ARM`, `TARGET_ARM`), and the few places that emit ARM instructions use their MIPS equivalents on the PSP.

The calling conventions differ where ILC lowers aggregates for ARM. ARM returns a structure of up to 4 bytes in a register, o32 returns every structure in memory, and they pass structures of floats differently. Scalars are lowered by LLVM on both sides and match. Of the runtime functions that managed code calls, only `RhpCreateTypeManager` returns a structure; on the PSP it returns the pointer instead.

LLVM's MIPS backend miscompiles some 64-bit shifts by a variable amount on 32-bit targets. `lowerShiftLeftParts` and `lowerShiftRightParts` build them from 32-bit shifts by the whole, unmasked amount and rely on the hardware to use its low 5 bits, but the optimizer treats those shifts as undefined for amounts of 32 or more. When it can prove the amount is that large, it folds the result to zero. `x << BitOperations.LeadingZeroCount(x)` with a zero upper half is such a case, and it broke the shortest formatting of `float` and `Half` (`1.5f` printed `0. `). C and C++ are affected the same way. The pass plugin `ExpandI64Shifts` expands these shifts into 32-bit operations with masked amounts after the optimizer has run. The o32 sysroot script builds it first and the compiler wrappers of the sysroot load it, so the C libraries and the runtime get it too, and the SDK script copies it into the SDK for the managed code. The sysroot script checks that the wrappers load it: it compiles a source with variable 64-bit shifts and fails if any remain in the IR.

TODO-LLVM: no report of this bug was found in LLVM's issue tracker. Remove the plugin from the wrappers and the SDK once LLVM's MIPS backend masks the amounts itself.

## The o32 sysroot

pspdev compiles its libraries with gcc for Sony's EABI, which clang does not support. The runtime and the application therefore build against an o32 sysroot, `PSP_O32`: pspdev's newlib, pthread-embedded and pspsdk rebuilt by clang for the o32 ABI, with shims at the kernel imports that take more arguments than o32 passes in registers. Everything that runs in user mode, including the application's other code, must come from clang or rustc: pspdev's gcc with `-mabi=32` passes a second leading `float` argument in a different register than LLVM. The sysroot provides:

| Path | Contents |
| --- | --- |
| `bin/psp-o32-clang`, `bin/psp-o32-clang++` | clang with the PSP flags: `--target=mipsel-unknown-elf -mcpu=mips2 -mabi=32 -msingle-float -mfp32 -mno-abicalls -fno-pic -G0 -femulated-tls` and the `ExpandI64Shifts` plugin. It assembles with pspdev's `psp-as`, which knows the Allegrex and VFPU instructions. |
| `bin/psp-o32-link` | Links with pspdev's `psp-gcc` and the o32 libraries. |
| `bin/psp-prxgen` | pspdev's `psp-prxgen`, fixed to copy `.init_array` into the module. |
| `lib/ExpandI64Shifts.so` (`.dylib` on macOS) | The pass plugin. |
| `psp/lib`, `psp/sdk` | The o32 libraries, headers, linker scripts and startup files. 64-bit atomics come from its libatomic, which masks interrupts (`src/native/minipal/embedded/irqatomic.h`). |
| `psp/sdk/include/psp-o32-callback.h` | `PSP_O32_CALLBACK_<Type>(adapter, handler)`, which declares `adapter` with the type of a firmware callback and defines it as an EABI to o32 adapter around the o32 function `handler`. |

`eng/embedded/psp/build-o32-sysroot.sh` builds it from the commits of newlib, pthread-embedded and pspsdk that pspdev builds, and the compiler-rt builtins of LLVM. It needs pspdev (`PSPDEV`), clang with `llvm-config` and the LLVM headers (for the plugin), git, curl and perl, and builds autoconf and automake if they are not on the `PATH`. It checks the SHA-256 hashes of their tarballs before it builds them.

```bash
PSPDEV=/path/to/pspdev ./eng/embedded/psp/build-o32-sysroot.sh /path/to/psp-o32
```

The sources go to `PSP_O32_SRC`, or else to `build/src` in the sysroot. Name steps after the directory to run only those, for example `shims crt`. The steps are `fetch host plugin wrappers selftest newlib pthread pspsdk shims crt builtins atomic support specs`. The build takes about 5 minutes on 16 cores.

## Prerequisites

- pspdev, for its binutils, the libstdc++ headers and the packaging tools. Set `PSPDEV` to its installation.
- The o32 sysroot. Set `PSP_O32` to it.
- clang and the LLVM tools, as for [Horizon](nativeaot-llvm-horizon.md#prerequisites), with the headers and `llvm-config` for the pass plugin. The scripts take them from `LLVM_BIN`, or else from the `PATH`.
- cmake, ninja and python3.
- An ILC with the LLVM backend for the build machine.

## Build the SDK

Run the following from the repository root.

```bash
PSPDEV=/path/to/pspdev PSP_O32=/path/to/psp-o32 ./eng/embedded/build-embedded-sdk.sh psp
```

The script sources `eng/embedded/psp/env.sh`, which checks `PSPDEV` and `PSP_O32`. It builds the runtime into `artifacts/obj/coreclr/psp.arm.Release` and installs it, then copies the linux-arm managed libraries and the pass plugin next to it, as for Horizon. It stops if the managed libraries are missing or not built with the runtime's offsets (`AsmOffsets.cs`, compared by hash with the `.nativeaot-flavor` stamp that the build of CoreLib writes) or for another byte order, and prints the commands that build them. They need the offsets of the PSP runtime, and `NativeAotLlvmAsmOffsets` points System.Private.CoreLib at that file, so that the offsets of a regular linux-arm build are not touched. On a clean checkout, run the printed commands, which look like this, then run the script again:

```bash
./build.sh clr.nativeaotlibs -a arm -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmEmbeddedPlatform=psp /p:NativeAotLlvmAsmOffsets=$PWD/artifacts/obj/coreclr/psp.arm.Release/nativeaot/Runtime/Llvm/AsmOffsets.cs
./build.sh libs.sfx -a arm -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmEmbeddedPlatform=psp /p:NativeAotLlvmAsmOffsets=$PWD/artifacts/obj/coreclr/psp.arm.Release/nativeaot/Runtime/Llvm/AsmOffsets.cs
./eng/embedded/build-embedded-sdk.sh psp
```

`MANAGED_ARTIFACTS` and `JOBS` work as for Horizon, and System.Security.Cryptography comes from the browser build as there. The PSP runtime has the same offsets as the Horizon one, so both SDKs can take the same managed libraries, but the script checks them against the offsets of the runtime that it builds, so build them for the embedded platform that you build the SDK of. Their frozen object heap, which holds the `Type` objects that are created at run time, takes small blocks from the native heap. A frozen object heap that reserves 4 MB at a time does not fit in the memory block of the PSP: `GetType()` throws `OutOfMemoryException` for many types, and so does the formatting of exceptions.

`./eng/embedded/build-embedded-sdk.sh psp --runtime-only` stops after the runtime is installed, without the managed libraries. The build-only CI job (`.github/workflows/nativeaot-llvm-embedded.yml`) runs that in the `pspdev/pspdev` container. That image does not have clang or the o32 sysroot, so the job runs `eng/embedded/psp/ci-setup.sh` instead of the default setup: it installs clang and the tools with `apk` and builds the sysroot into a directory that the job caches, keyed on the hash of `eng/embedded/psp` and `irqatomic.h`. The job only builds; nothing runs on a PSP or in PPSSPP.

## SDK layout

Everything is in `artifacts/bin/coreclr/psp.arm.Release/aotsdk`.

| Path | Contents |
| --- | --- |
| `ExpandI64Shifts.so` (`.dylib` on macOS) | The pass plugin for clang that the managed code must be compiled with. It runs in the clang of `LLVM_BIN`. |
| `libRuntime.Llvm.a` | The runtime and the workstation GC. |
| `libEmulatedExceptionHandling.a` | Exception dispatch for `LlvmExceptionHandlingModel=emulated`. |
| `libstandalonegc-disabled.Llvm.a` | Turns off loading a standalone GC. |
| `libSystem.Native.a` | The part of System.Native that the managed libraries need on the embedded platforms. |
| `libaotminipal.a` | Platform helpers used by the runtime and System.Native. |
| `libbootstrapperdll.Llvm.o` | Startup code for a library that the host calls into. |
| `llvm/` | System.Private.CoreLib and the other private managed libraries. |
| `framework/` | The framework assemblies. |

## Compile and link an application

Pass ILC the same arguments as for [Horizon](nativeaot-llvm-horizon.md#compile-and-link-an-application), with the ARMv7 target (`--codegenopt:Target=armv7-unknown-linux-gnueabihf`). Compile each bitcode module that ILC writes into its own directory, here `managed/`, so that the link below does not pick up the host's objects twice, with the pass plugin of the SDK:

```bash
$PSP_O32/bin/psp-o32-clang -fintegrated-as -O2 -ffunction-sections -fdata-sections -Wno-override-module \
  -fpass-plugin=$SDK/ExpandI64Shifts.so -c module.bc -o managed/module.o
```

Managed code needs no Allegrex instructions, and goes through LLVM's assembler: LLVM writes names such as `Array_1<UInt8>` unquoted in the `.ent` directives of MIPS assembly, which `psp-as` rejects.

Link with the sysroot, then make the module and the `EBOOT.PBP` with pspdev's tools and the sysroot's `psp-prxgen`:

```bash
$PSP_O32/bin/psp-o32-link -specs=$PSP_O32/psp/lib/o32-prx.specs -Wl,-q,-T$PSP_O32/psp/sdk/lib/linkfile.prx \
  -Wl,-zmax-page-size=128 -Wl,--gc-sections -o app.elf host.o managed/*.o \
  $SDK/libbootstrapperdll.Llvm.o $SDK/libRuntime.Llvm.a $SDK/libEmulatedExceptionHandling.a \
  $SDK/libstandalonegc-disabled.Llvm.a $SDK/libSystem.Native.a $SDK/libaotminipal.a \
  $PSP_O32/psp/sdk/lib/prxexports.o -lm
psp-fixup-imports app.elf
$PSP_O32/bin/psp-prxgen app.elf app.prx
mksfoex -d MEMSIZE=1 "App" PARAM.SFO
pack-pbp EBOOT.PBP PARAM.SFO NULL NULL NULL NULL NULL app.prx NULL
```

pspdev's `psp-prxgen` copies only `PROGBITS` sections into the module. clang puts static constructors in `.init_array`, so with it they load as zeros, and starting the module jumps to its base address.

Thread locals are emulated: `psp-o32-clang` passes `-femulated-tls`.

## Host requirements

The host is a regular pspsdk application that calls the managed exports.

- Give the main thread a real stack, for example `PSP_MAIN_THREAD_STACK_SIZE_KB(256)`. The runtime gives each thread a shadow stack of the same size as its native stack and checks managed code against both. Threads that run managed code need a real stack too; the default of pthread-embedded is 32 KB.
- Size the memory blocks. newlib's heap (`PSP_HEAP_SIZE_KB`) holds the native objects of the runtime and the `Type` objects created at run time, about 64 KB for a small application. The runtime takes a second block of `_nativeaot_memory_size` bytes (8 MB by default) from the user partition at startup for the GC heap and the shadow stacks. Define it as an `unsigned int` in the host to change it. The runtime also starts a finalizer thread with a 256 KB stack.
- Set `MEMSIZE=1` in `PARAM.SFO` to get the memory of the later models.
- A thread that has run managed code may exit if it is a pthread. pthread-embedded runs the thread-specific destructors when a pthread exits, so the runtime detaches it.

## Memory

The PSP has no MMU, so the runtime manages its block like the window of Horizon, without mapping: reserving and committing mark pages in a bitmap, committing also zeroes them, and the whole block is memory taken from startup. Decommitted pages stay accessible. The default GC segments of a 32-bit target (16 MB each for small, large and pinned objects) would not fit, so the PSP GC starts with a 2 MB segment for small objects and 1 MB segments for large and pinned ones, 4 MB in all, and grows by 2 MB segments. `GCSegmentSize` (2 MB or more) still overrides them; large and pinned objects get segments of half its size. A hard limit (`GCHeapHardLimit`) sizes each segment to at least 4 MB, so on the PSP the size of the block is the limit instead. The toolchain file turns the small segments on (`NAOT_EMBEDDED_SMALL_GC_SEGMENTS`).

A small application runs in a 5 MB block. In the default configuration it is about 3 MB of code and data (2.1 MB of managed code, 0.36 MB of runtime), 4 MB of newlib heap, the 8 MB block and two 256 KB stacks, which leaves 8.5 MB of the 24 MB free.

## Threads

The PSP has one core, which sees its own memory accesses in order. Another thread can only observe them after a context switch, so the process-wide memory barrier only orders the accesses of the current thread (`sync`). The scheduler does not share time between threads of the same priority: a thread runs until it blocks or a thread of higher priority wakes. The runtime and the GC therefore sleep for 1 ms (`sceKernelDelayThread`) when they yield while they wait for another thread, so that threads of a lower priority run too. pthread-embedded takes the deadlines of condition variables on `CLOCK_REALTIME` whatever clock the condition has, so the toolchain file answers `HAVE_PTHREAD_CONDATTR_SETCLOCK` with 0, and the runtime and System.Native wait on `CLOCK_REALTIME` as they do where the function is missing.

## Limitations

- There are no signals. A hardware fault ends the process. The compiler checks null references, integer division and stack overflow explicitly.
- The runtime does not map executable data pages, so there are no delegate thunks. Use `UnmanagedCallersOnly` function pointers instead of `Marshal.GetFunctionPointerForDelegate`.
- P/Invokes and unmanaged entry points must not take or return structures by value: ILC lowers them for ARM. Pass pointers to them instead.
- The FPU is single precision. `double` arithmetic runs in software.
- System.Native only has what the core managed libraries need. An API that needs more fails to link.
- There is no EventPipe and no crash dump.
- The port has run in PPSSPP, not yet on hardware. The changes since then (the shared embedded platform layer, the sysroot with the plugin) have only been built, not run.

## Run in PPSSPP

PPSSPP runs an `EBOOT.PBP` directly. Its log shows what the application writes to the standard streams as `[Printf]` lines. Choose the PSP-1000 model to test within 24 MB.

## Smoke test

`src/tests/nativeaot/Embedded/Psp/PspSmoke.cs` is a plain C# file without a project, so that it builds with the SDK like any other application. It tests what a wrong PSP port gets wrong:

| Test | What it checks |
| --- | --- |
| `FloatFormatting` | `float`, `double`, `Half` and `decimal` formatting and parsing, among them `1.5f.ToString()` being `1.5`, which the missing shift plugin breaks. |
| `Shifts` | 64-bit shifts by amounts around 32 and 64, and `x << LeadingZeroCount(x)`. |
| `Interlocked64` | `Interlocked` operations on `long` across 2^32, from one thread and from four threads that add concurrently, which would lose updates if the atomics were not atomic. |
| `ThreadsThenGC` | Threads that allocate and return, then collections: a thread that returns must be detached, or the GC reads a thread that is gone. |
| `GCInWindow` | Garbage that fills the 8 MB window many times over while a smaller set stays alive, a large object, and an allocation larger than the window that must throw `OutOfMemoryException`, after which the heap still works. |

The test cannot run in CI: it needs PPSSPP or a PSP. To run it:

1. Compile the file with ILC and the SDK, with the arguments above and `--export-unmanaged-entrypoints`. `Program.Run` is exported as `psp_smoke_run`.
2. Compile the bitcode into `managed/` and link it with a host, as above.
3. Let the host initialize the runtime as for any application, with 256 KB stacks, then call `psp_smoke_run` from the main thread. It returns the number of tests that failed, so 0 means success. Each test prints `PASS` or `FAIL` and the reason with `Console.WriteLine`, which PPSSPP shows as `[Printf]` lines in its log.

`Program.Main` runs the same tests, so the file also builds and runs as a regular .NET program on a development machine. That checks the tests, not the port.
