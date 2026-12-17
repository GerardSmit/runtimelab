# Building the NativeAOT-LLVM runtime for the Wii

The Wii has one PowerPC 750 core (Broadway), big-endian, with a double-precision FPU, 24 MB of MEM1 and about 54 MB of MEM2 for an application. ILC compiles the managed code as it would for big-endian ARM. clang then compiles the bitcode for the PowerPC EABI, and devkitPPC links it with libogc into a DOL.

For GameCube use `eng/embedded/build-embedded-sdk.sh gamecube` and the printed managed build commands, which select `NativeAotLlvmEmbeddedPlatform=gamecube` and its own offsets. The port uses the same big-endian bitcode and libogc PAL. Link the host with `-mogc` and `-L$DEVKITPRO/libogc/lib/cube` in place of the Wii flags below. The default window is 6 MiB and there is no MEM2. The link test produces a DOL. Running a managed application within MEM1 remains unverified.

The runtime is the one of the [PSP](nativeaot-llvm-psp.md) and [Horizon](nativeaot-llvm-horizon.md): the workstation GC without concurrent collections, the portable helpers and emulated exception handling, on the embedded platform OS layer (`src/coreclr/gc/embedded`, `src/coreclr/nativeaot/Runtime/embedded`, the embedded platform parts of `PalUnix.cpp` and `src/native/libs/System.Native/embedded`), here over libogc's threads. What is specific to the Wii is in the `wii` directories of that layer and of `src/native/minipal/embedded`, in `eng/native/embedded/wii.toolchain.cmake` and in `eng/embedded/wii`. The managed libraries are the linux-arm ones, with CoreLib and the private libraries built big-endian.

## Big-endian ARM code on PowerPC

`--targetarch:armeb` is ARM with big-endian data: the type system, the layouts, the calling convention and every ARM switch in ILC stay as they are, and only the byte order changes. ILC emits its data in target order, gives the RVA data of `InitializeArray` and `CreateSpan` a byte-swapped copy per element size, and passes the JIT `JitBigEndian=1`, which guards the folds and transforms that assume little-endian memory. NativeFormat streams stay little-endian; the managed readers swap under `BIGENDIAN`. The LLVM target is `armebv7-unknown-linux-gnueabihf`.

The bitcode has no ARM intrinsics, and its data layout matches the PowerPC EABI for every type the JIT uses (64-bit integers and doubles are 8-aligned on both), so clang compiles it for PowerPC as it is. The runtime is built with the ARM definitions (`HOST_ARM`, `TARGET_ARM`) and `-DBIGENDIAN`, as the PSP runtime is for MIPS.

The calling conventions differ where ILC lowers aggregates for ARM: a structure passed or returned by value in a P/Invoke, an `UnmanagedCallersOnly` method or an unmanaged function pointer call arrives wrong. Scalars and pointers match.

## Prerequisites

- devkitPro with devkitPPC and libogc 3.2.1 or newer. Set `DEVKITPRO` to its installation, as devkitPro's installer does.
- clang and the LLVM tools, as for [Horizon](nativeaot-llvm-horizon.md#prerequisites). The script takes them from `LLVM_BIN`, or else from the `PATH`.
- cmake, ninja and python3.

## Build the SDK

The JIT and ILC must come from the same tree, since the JIT asks ILC for byte-swapped array data through a fork-only JIT-EE entry (`EEAI_GetArrayInitializationData`). To build them and the SDK, run the following from the repository root.

```bash
# The LLVM JIT and jitinterface (configure once with eng/native/gen-buildsys.sh and -DCLR_CMAKE_BUILD_LLVM_JIT=1)
ninja -C artifacts/obj/coreclr/osx.arm64.Release clrjit_universal_llvm32_arm64 jitinterface_arm64
# ILC, after copying the two libraries to artifacts/bin/coreclr/osx.arm64.Release/
./dotnet.sh build src/coreclr/tools/aot/ILCompiler/ILCompiler.csproj -c Release
./eng/embedded/build-embedded-sdk.sh wii
```

The script sources `eng/embedded/wii/env.sh`, which checks `DEVKITPRO`, sets `DEVKITPPC`, and says that the managed libraries are the linux-arm ones built big-endian (`EMBEDDED_BYTE_ORDER=big`). It builds the runtime into `artifacts/obj/coreclr/wii.arm.Release` and installs it. With `--runtime-only` it stops there: that is what the build-only CI job runs, in the `devkitpro/devkitppc` image, followed by `eng/embedded/wii/test-runtime.sh`. Without it, the script copies the managed libraries next to the runtime. It stops if they are missing or were not built for this runtime, and prints the commands that build them. They must be built big-endian (`IsBigEndian`), with the offsets of the Wii runtime: `NativeAotLlvmAsmOffsets` points System.Private.CoreLib at that file, so that the offsets of a regular linux-arm build are not touched. On a clean checkout, run the printed commands, which look like this, then run the script again:

```bash
./build.sh clr.nativeaotlibs -a arm -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmEmbeddedPlatform=wii /p:NativeAotLlvmAsmOffsets=$PWD/artifacts/obj/coreclr/wii.arm.Release/nativeaot/Runtime/Llvm/AsmOffsets.cs /p:IsBigEndian=true
./build.sh libs.sfx -a arm -os linux -c Release /p:NativeAotLlvm=true
./dotnet.sh build src/libraries/System.Security.Cryptography/src/System.Security.Cryptography.csproj -c Release \
  -f net11.0-browser -p:TargetOS=browser -p:TargetArchitecture=wasm -p:RuntimeFlavor=CoreCLR
./eng/embedded/build-embedded-sdk.sh wii
```

The managed libraries of every embedded platform land in `artifacts/bin/coreclr/linux.arm.Release/aotsdk/llvm`, and the little-endian ones of Horizon and the PSP and the big-endian ones of the Wii replace each other. The build of CoreLib therefore writes `.nativeaot-flavor` next to them, with the embedded platform, the byte order and the hash of the `AsmOffsets.cs` it was built with, and the script refuses libraries of the other byte order or of another runtime build. Build the SDKs of the embedded platforms one after the other from one checkout, rebuilding the managed libraries for each, or from separate checkouts (`MANAGED_ARTIFACTS`).

The big-endian build changes only CoreLib and the private libraries, so `FRAMEWORK_ARTIFACTS` can point at the `artifacts` directory of a checkout that built the linux-arm framework instead of `libs.sfx`. `MANAGED_ARTIFACTS` and `JOBS` work as for Horizon.

All embedded platform SDKs take System.Security.Cryptography from the browser build: its hashes are managed, and `RandomNumberGenerator` goes through `SystemNative_GetCryptographicallySecureRandomBytes`, where the Unix build would load OpenSSL at run time. That keeps libraries that reference it on rare paths (System.Text.Json seeds its own Marvin hash with it) linkable.

## SDK layout

Everything is in `artifacts/bin/coreclr/wii.arm.Release/aotsdk`.

| Path | Contents |
| --- | --- |
| `libRuntime.Llvm.a` | The runtime and the workstation GC. |
| `libEmulatedExceptionHandling.a` | Exception dispatch for `LlvmExceptionHandlingModel=emulated`. |
| `libstandalonegc-disabled.Llvm.a` | Turns off loading a standalone GC. |
| `libSystem.Native.a` | The part of System.Native that the managed libraries need on the embedded platforms. |
| `libaotminipal.a` | Platform helpers used by the runtime and System.Native. |
| `libstdc++compat.a` | The nothrow `new` and `delete` that the runtime calls. devkitPPC's gcc links no C++ library. |
| `libbootstrapperdll.Llvm.o` | Startup code for a library that the host calls into. |
| `llvm/` | System.Private.CoreLib and the other private managed libraries, big-endian. |
| `framework/` | The framework assemblies. |

## Compile and link an application

Pass ILC the arguments of [Horizon](nativeaot-llvm-horizon.md#compile-and-link-an-application) with the big-endian target: `--targetarch:armeb`, `--codegenopt:Target=armebv7-unknown-linux-gnueabihf` and `--codegenopt:LlvmExceptionHandlingModel=emulated`. Compile each bitcode module that ILC writes for the 750:

```bash
clang --target=powerpc-unknown-eabi -mcpu=750 -mhard-float -femulated-tls -Xclang -fno-use-init-array \
  -O2 -ffunction-sections -fdata-sections -Wno-override-module -c module.bc -o managed/module.o
```

Thread-locals are emulated: r2 is the EABI small data base and libogc sets up no TLS block. libgcc's `__emutls_get_address` and `__cxa_thread_atexit` need pthread keys, which libogc does not have, so the runtime provides its own over `KThread::user` (`PalWii.cpp`). libogc's linker script keeps only `.ctors`, and `--gc-sections` drops `.init_array`; clang's driver ignores a plain `-fno-use-init-array` for this triple, so it goes through `-Xclang`, for the runtime and for the bitcode.

The objects go in their own directory, `managed/`, so that the link below does not pick up the host's objects twice. Link with devkitPPC's gcc and libogc (`-mrvl` and `lib/wii`), then make the DOL:

```bash
powerpc-eabi-gcc -mrvl -mcpu=750 -meabi -mhard-float -Wl,--gc-sections -o app.elf host.o managed/*.o \
  $SDK/libbootstrapperdll.Llvm.o $SDK/libRuntime.Llvm.a $SDK/libEmulatedExceptionHandling.a \
  $SDK/libstandalonegc-disabled.Llvm.a $SDK/libSystem.Native.a $SDK/libaotminipal.a $SDK/libstdc++compat.a \
  -L$DEVKITPRO/libogc/lib/wii -logc -lm
elf2dol app.elf app.dol
```

## Host requirements

The host is a regular libogc application that calls the managed exports.

- Tell the runtime the size of the main stack. libogc does not expose it, so the runtime assumes 128 KB unless the host defines `_nativeaot_main_stack_size` (a `u32`). A host that moves the main thread to its own stack with `__ppc_main_sp` must define it.
- Size the memory window. The runtime takes `_nativeaot_memory_size` bytes (16 MB by default; define it as a `u32` to change it) for the GC heap, the shadow stacks and its native data. By default the block comes from newlib's heap, which moves on to MEM2 for good once MEM1 cannot take a request, so the rest of MEM1 goes unused. A host can place it instead by defining `void* _nativeaot_memory_reserve(size_t size, size_t alignment)`, for example off the top of an arena with `SYS_SetArena2Hi`, where newlib's heap does not reach.
- Leave the `user` field of `KThread` alone. The runtime keeps the thread-locals of every thread that runs managed code, and their destructors, in `KThread::user`, so the host and the other libraries it links must not use that field for threads that run managed code (libogc and newlib do not).
- The threads that the runtime and System.Native create (managed threads, the GC, the finalizer, the thread pool) know their stack: they ask for its size, and the runtime records it. Threads of the host that run managed code should be created with `pthread_create` or `LWP_CreateThread` and no stack of their own. The runtime then infers their stack from the block libogc allocates with the thread, and for a thread that has a stack of its own it assumes 64 KB. The main thread uses `__ppc_main_sp` and the size above.
- A thread of the host that has run managed code must end by returning from its first function: the runtime then detaches it and frees its thread-locals on the way out, through a hook that replaces the return address in the thread's initial frame the first time the thread uses a thread-local. A thread that ends with `pthread_exit` or `KThreadExit` skips the hook and stays attached, and the GC would read its stack. The threads that the runtime creates need no hook: they are detached when their start routine returns.
- libogc up to 3.2.1 leaves a thread that exits the owner of the FPU, so the next thread to use the FPU saves its registers into the freed control block. The runtime clears the owner for the threads that it detaches, when the `ogc/libversion.h` that it builds against is 3.2.1 or older. The fix is in libogc's repository (7d4b8b3) but in no release yet; a host that exits its own threads without returning (see above) should clear SPRG3 itself, with interrupts off, if it is the current thread.
- The runtime defines the 64-bit `__atomic_*_8` functions weakly, with interrupts masked: Broadway has no 64-bit load-reserve and devkitPPC ships no libatomic. A host may define its own.

## Memory

The runtime manages its window like the PSP's: reserving and committing mark pages in a bitmap, and the whole block is memory taken from startup. The GC starts with a 2 MB segment for small objects and 1 MB segments for large and pinned ones, 4 MB in all, and grows by 2 MB segments. The main thread's shadow stack, as large as the main stack, also comes from the window. A window of 4 MB or less fails at startup (`GC heap initialization failed`). A small application runs in 5 MB; an engine with a 1 MB main stack and its game scripts needs about 5.5 MB.

## Threads

The 750 has one core. The process-wide memory barrier orders the accesses of the current thread (`sync`), and the 64-bit atomics mask interrupts (`src/native/minipal/embedded/wii/atomic.c`, over `irqatomic.h`). libogc runs no thread-exit hooks and no TLS destructors. The threads that the runtime and System.Native create run the destructors of their thread-locals and free them when their start routine returns; for the threads of the host see Host requirements.

## Limitations

- There is no cryptographic random source: libogc has none, and devkitPPC's newlib `getentropy` needs a `_getentropy_r` that libogc does not provide. `RandomNumberGenerator` and `Guid.NewGuid` throw `CryptographicException`.
- P/Invokes and unmanaged entry points must not take or return structures by value: ILC lowers them for ARM. Pass pointers to them instead.
- There are no signals. A hardware fault ends the process. Dolphin with the MMU off reads low addresses without faulting, so a null dereference in native code can pass silently.
- `Exception.StackTrace` is null, as on every NativeAOT-LLVM embedded platform.
- On big-endian targets the JIT does not fold `CreateSpan` data (it loads the swapped copy at run time), does not unroll string and span comparisons, and keeps a wide load before a narrowing cast. SIMD constants are still in host order; the 750 has no SIMD the JIT uses.
- There is no EventPipe and no crash dump.
- GameCube support is experimental. Only the native build and DOL link have been verified.
- The port has run in Dolphin, not yet on hardware.

## Run in Dolphin

Dolphin runs a DOL directly, as a Wii or GameCube program. Its log shows `OSReport` text. A GameCube DOL has no region, so Dolphin uses its fallback region, PAL unless `FallbackRegion = 1` is set.

## Tests

`src/tests/nativeaot/Embedded/Wii` has a link test for the 64-bit atomics, which the build-only CI job runs (`eng/embedded/wii/test-runtime.sh`), and a managed smoke test (`WiiSmoke.cs`) for Dolphin or a Wii that checks the byte order of the managed libraries, the data that ILC swaps, formatting, threads, the stack bounds, thread-locals and a resource. Its README says how to build and run them. Nothing in CI runs on a console or an emulator.
