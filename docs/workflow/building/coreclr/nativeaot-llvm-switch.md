# Building the NativeAOT-LLVM runtime for the Nintendo Switch

The Nintendo Switch runs Horizon on a Tegra X1 with four Cortex-A57 cores (AArch64). This document is for developers who build the runtime and link C# into a homebrew application. ILC compiles the managed code as it would for linux-arm64. clang then compiles the bitcode for bare AArch64, and devkitA64 links it with libnx into a homebrew `.nro`.

The runtime uses the workstation GC without concurrent collections, the portable helpers and emulated exception handling. Its OS layer sits on newlib and libnx, under the OS name `switch`. The Switch is one of the [embedded platforms](nativeaot-llvm-embedded.md), and the only 64-bit one: the runtime is built with the ARM64 model, and the GC uses regions. The managed libraries are the linux-arm64 ones, built with the LLVM flavor.

## Prerequisites

- devkitPro with devkitA64 and libnx. Set `DEVKITPRO` to its installation, as devkitPro's installer does.
- clang and the LLVM tools, at least as new as the LLVM that the JIT is built with, so that clang reads the bitcode that ILC writes. The script takes them from `LLVM_BIN`, or else from the `PATH`. Apple's clang cannot read that bitcode.
- cmake, ninja and python3.
- An ILC with the LLVM backend for the build machine and the 64-bit LLVM JIT (`clrjit_universal_llvm64_<arch>`). The 32-bit JIT that the other embedded platforms use (`clrjit_universal_llvm32_<arch>`) cannot compile for linux-arm64.

## Build the SDK

Run the following from the repository root.

```bash
./eng/embedded/build-embedded-sdk.sh switch
```

The script sources `eng/embedded/switch/env.sh`, which checks `DEVKITPRO` and sets `DEVKITA64`. It builds the runtime into `artifacts/obj/coreclr/switch.arm64.Release` and installs it. It then copies the linux-arm64 managed libraries next to it, which must be built with the offsets of the Switch runtime. On a clean checkout, run the commands that the script prints, which look like this, then run the script again:

```bash
./build.sh clr.nativeaotlibs -a arm64 -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmAsmOffsets=$PWD/artifacts/obj/coreclr/switch.arm64.Release/nativeaot/Runtime/Llvm/AsmOffsets.cs
./build.sh libs.sfx -a arm64 -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmAsmOffsets=$PWD/artifacts/obj/coreclr/switch.arm64.Release/nativeaot/Runtime/Llvm/AsmOffsets.cs
./eng/embedded/build-embedded-sdk.sh switch
```

The offset check, `MANAGED_ARTIFACTS`, `JOBS` and System.Security.Cryptography work as on Horizon, see [Build the SDK](nativeaot-llvm-horizon.md#build-the-sdk) there. The managed libraries land in the linux-arm64 output directories, so they replace the ones of a regular linux-arm64 build.

The SDK is in `artifacts/bin/coreclr/switch.arm64.Release/aotsdk`. It has the files of the [Horizon SDK](nativeaot-llvm-horizon.md#sdk-layout) except `strip-unaligned-relocs.py`, which an `.nro` does not need.

CI does not build the Switch SDK. The SDK job of `.github/workflows/nativeaot-llvm-embedded.yml` builds the managed libraries for 32-bit ARM only, so `env.sh` sets no `EMBEDDED_CI_IMAGE`.

## Compile and link an application

Pass ILC the usual arguments for a native library, with these target arguments:

```text
--targetos:linux
--targetarch:arm64
--codegen:llvm
--codegenopt:Target=aarch64-unknown-linux-gnu
--codegenopt:LlvmExceptionHandlingModel=emulated
--nativelib
--export-unmanaged-entrypoints
--generateunmanagedentrypoints:System.Private.CoreLib,HIDDEN
--directpinvoke:libSystem.Native
--resilient
```

Reference the assemblies in `llvm/` and `framework/`, and initialize `System.Private.CoreLib`, `System.Private.StackTraceMetadata`, `System.Private.TypeLoader` and `System.Private.Reflection.Execution` with `--initassembly`. Turn on invariant globalization, since there is no ICU. Turn on `System.TimeZoneInfo.Invariant` too if the application reads the local time: without it, `TimeZoneInfo` reads the time zone files through functions that System.Native does not have, and the link fails.

Compile each bitcode module that ILC writes into its own directory, here `managed/`:

```bash
clang --target=aarch64-none-elf -march=armv8-a+crc+crypto -mtune=cortex-a57 -fPIE -femulated-tls -O2 \
  -ffunction-sections -fdata-sections -Wno-override-module -c module.bc -o managed/module.o
```

The bitcode is for `aarch64-unknown-linux-gnu`, which has the data layout of `aarch64-none-elf`. `-Wno-override-module` turns off the warning about the change of triple. `-femulated-tls` is required: the managed code reads the thread locals of the runtime (`tls_CurrentThread` and the stack limits) through libgcc's emulated TLS, as the runtime does.

Link with devkitA64, then turn the ELF into an `.nro`:

```bash
aarch64-none-elf-g++ -specs=$DEVKITPRO/libnx/switch.specs -march=armv8-a+crc+crypto -mtune=cortex-a57 -mtp=soft -fPIE \
  -o app.elf host.o managed/*.o \
  $SDK/libbootstrapperdll.Llvm.o $SDK/libRuntime.Llvm.a $SDK/libEmulatedExceptionHandling.a \
  $SDK/libstandalonegc-disabled.Llvm.a $SDK/libSystem.Native.a $SDK/libaotminipal.a \
  -L$DEVKITPRO/libnx/lib -lnx -lm
$DEVKITPRO/tools/bin/nacptool --create "App" "Author" "1.0.0" app.nacp
$DEVKITPRO/tools/bin/elf2nro app.elf app.nro --nacp=app.nacp
```

## Host requirements

The host is a regular libnx application that calls the managed exports.

- Size the memory window if 128 MB does not suit the application: define `_nativeaot_memory_size` as a `u32`. See [Memory](#memory).
- Give libgcc's emulated TLS key the last TLS slot if a thread that the host creates exits after it has run managed code. libnx runs the destructors of the TLS keys in slot order when a thread exits. The runtime detaches the thread from the destructor of a thread local, which has to run before libgcc's destructor frees the thread's variables. A constructor of the host can take every free slot with `pthread_key_create`, read an emulated thread local, which creates libgcc's key in the last slot, and then free the other slots. Without it, a thread of the host that has run managed code must never exit, or the next GC reads the freed thread.
- Define `__syscall_thread_detach`, which libsysbase's `pthread_detach` calls and libnx does not define. libsysbase's `pthread_create` ignores `PTHREAD_CREATE_DETACHED`, so the runtime calls `pthread_detach` on each thread that it creates (`new Thread(...)`, the thread pool). Without the hook, `pthread_detach` fails, and each of those threads keeps its stack (256 KB by default) and its handle when it ends. An implementation frees a thread that has ended with `threadClose` and `__libnx_free`. It must not wait for a thread that still runs: it can keep it and free it on a later call.
- Do not move a thread to another core after it has run managed code. See [Threads](#threads).

## Memory

The window is one block that the runtime takes from newlib's heap with `memalign` at startup: libnx gives the free memory of the process to newlib's heap, so the runtime cannot map pages outside of it. Committing only marks and zeroes pages. The window is 128 MB unless the host defines `_nativeaot_memory_size`. The runtime stops with a message if newlib cannot allocate it. The native objects of the runtime come from newlib's heap outside the window.

The GC takes half of the window for its regions. It needs 20 regions to start: 4 for small objects, and 8 each for the large and the pinned objects. With the default 1 MB regions, a window under 40 MB fails at startup (`GC heap initialization failed`). A window just above that starts but runs out of memory early, since every large object takes a region of 8 MB. The smoke test, which allocates a few MB, needs 64 MB. Smaller regions lower the minimum: with `--runtimeknob:System.GC.RegionSize=262144`, a window of 16 MB starts. The other half of the window holds the bookkeeping of the GC, the shadow stacks of the threads and the frozen objects of the managed libraries.

## Threads

Managed code runs on one core. The process-wide memory barrier (a full fence, `dmb ish`, in `src/native/minipal/embedded/barrier.c`) only orders the accesses of the current core, and the GC needs the accesses of every thread that runs managed code to be ordered when it suspends them. So the runtime pins every thread that attaches, its own and the host's, to the ideal core of the main thread (core 0 by default) with `svcSetThreadCoreMask`. libnx's pthreads may otherwise run on any core of the process. The atomics are the AArch64 exclusive loads and stores. They need no interrupt masking, unlike the 64-bit atomics of the 32-bit platforms.

Horizon schedules strictly by priority. The main thread of an application usually has priority 0x2C, and libnx's pthreads have 0x3B, a lower one. The runtime and the GC sleep for 1 ms whenever they yield, so that the threads of a lower priority on the same core make progress.

The runtime and the managed code use emulated TLS. libgcc keeps the variables of each thread under one pthread key, which libnx maps to one of its TLS slots. A thread runs on a mirror of its stack that libnx maps when it creates the thread, and the runtime reads the bounds of that mirror from `threadGetSelf()`. libnx's `pthread_attr_setstacksize` only takes whole pages, so the runtime and System.Native round the stacks of their threads up to 4 KB.

libnx's `sysctlbyname` asks the BSD socket service, which blocks until the application initializes sockets. The toolchain file sets `HAVE_SYSCTLBYNAME` to 0, and minipal reports the baseline ARM64 features.

## Limitations

- There is no file IO. System.Native only has what the core managed libraries need, and an API that needs more, such as `System.IO.File`, fails to link. Read files in the host, through newlib's stdio on libnx's `sdmc:` and `romfs:` devices, and pass the data to managed code.
- There is no cryptographic random source: newlib's `getentropy` needs a `_getentropy_r` that libnx does not provide. `RandomNumberGenerator` and `Guid.NewGuid` throw `CryptographicException`.
- With `System.TimeZoneInfo.Invariant`, the local time is UTC.
- Managed code runs on one of the four cores. Work on the other cores has to stay in native code.
- There are no signals. A hardware fault ends the process. The compiler checks null references, integer division and stack overflow explicitly.
- The runtime does not map executable data pages, so there are no delegate thunks. `Marshal.GetFunctionPointerForDelegate` throws `PlatformNotSupportedException`. Use `UnmanagedCallersOnly` function pointers instead.
- There is no EventPipe and no crash dump.
- The port has run in Eden, not yet on hardware.
