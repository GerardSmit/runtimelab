# Building the NativeAOT-LLVM runtime for the PS Vita

The PS Vita has a quad-core Cortex-A9 (ARMv7-A, NEON), of which applications get three cores, and 512 MB of memory. ILC emits native objects and VitaSDK links them with the Vita runtime into a homebrew `.vpk`.

The runtime is the one of [Horizon](nativeaot-llvm-horizon.md): the workstation GC without concurrent collections, the portable helpers and emulated exception handling. Its OS layer sits on newlib and pthread-embedded, and shares most of its code with Horizon (`src/coreclr/gc/embedded`, `src/coreclr/nativeaot/Runtime/embedded`, the embedded platform parts of `PalUnix.cpp` and `src/native/libs/System.Native/embedded`). What is specific to the Vita is in the `vita` directories next to them and in `src/native/minipal/embedded/vita`. The managed libraries are the linux-arm ones, built with the LLVM flavor.

## Prerequisites

- VitaSDK. Set `VITASDK` to its installation, as VitaSDK's install instructions say.
- clang and the LLVM tools, as for [Horizon](nativeaot-llvm-horizon.md#prerequisites). The script takes them from `LLVM_BIN`, or else from the `PATH`.
- cmake and ninja.
- An ILC with the LLVM backend for the build machine.

## Build the SDK

Run the following from the repository root.

```bash
./eng/embedded/build-embedded-sdk.sh vita
```

The script sources `eng/embedded/vita/env.sh`, which checks `VITASDK`. It builds the runtime into `artifacts/obj/coreclr/vita.arm.Release` and installs it. It then copies the linux-arm managed libraries next to it. It stops if they are missing or older than the runtime's offsets (`AsmOffsets.cs`), and prints the commands that build them. The managed libraries need the offsets of the Vita runtime, and `NativeAotLlvmAsmOffsets` points System.Private.CoreLib at that file, so that the offsets of a regular linux-arm build are not touched. On a clean checkout, run the printed commands, which look like this, then run the script again:

```bash
./build.sh clr.nativeaotlibs -a arm -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmAsmOffsets=$PWD/artifacts/obj/coreclr/vita.arm.Release/nativeaot/Runtime/Llvm/AsmOffsets.cs
./build.sh libs.sfx -a arm -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmAsmOffsets=$PWD/artifacts/obj/coreclr/vita.arm.Release/nativeaot/Runtime/Llvm/AsmOffsets.cs
./eng/embedded/build-embedded-sdk.sh vita
```

The managed libraries land in the linux-arm output directories, so they replace the ones of a regular linux-arm build. The Vita runtime has the same offsets as the Horizon one, so both SDKs take the same managed libraries.

Set `MANAGED_ARTIFACTS` to the `artifacts` directory of another checkout to take the managed libraries from there, and `JOBS` to change the number of parallel compile jobs (the number of CPUs by default).

System.Security.Cryptography comes from the browser build of this repository instead: its hashes are managed, and `RandomNumberGenerator` goes through System.Native, where the Unix build would load OpenSSL at run time. The script stops if it is missing and prints the command that builds it.

## SDK layout

Everything is in `artifacts/bin/coreclr/vita.arm.Release/aotsdk`.

| Path | Contents |
| --- | --- |
| `libRuntime.Llvm.a` | The runtime and the workstation GC. |
| `libEmulatedExceptionHandling.a` | Exception dispatch for `LlvmExceptionHandlingModel=emulated`. |
| `libstandalonegc-disabled.Llvm.a` | Turns off loading a standalone GC. |
| `libSystem.Native.a` | The part of System.Native that the managed libraries need on the embedded platforms. |
| `libaotminipal.a` | Platform helpers used by the runtime and System.Native. |
| `libbootstrapperdll.Llvm.o` | Startup code for a library that the host calls into. |
| `llvm/` | System.Private.CoreLib and the other private managed libraries. |
| `framework/` | The framework assemblies. |

The other files are built for completeness and are not needed to link an application.

## Compile and link an application

Pass ILC the same arguments as for Horizon, with an ARMv7 target:

```text
--targetos:linux
--targetarch:arm
--codegen:llvm
--codegenopt:LlvmConsole=vita
--codegenopt:ObjectWriter=native
--codegenopt:LlvmExceptionHandlingModel=emulated
--nativelib
--export-unmanaged-entrypoints
--generateunmanagedentrypoints:System.Private.CoreLib,HIDDEN
--directpinvoke:libSystem.Native
--resilient
```

Stage the objects in `managed/` as described under [console object output](nativeaot-llvm-embedded.md#console-object-output).

Link with VitaSDK, then package the ELF:

```bash
arm-vita-eabi-g++ -mthumb -mcpu=cortex-a9 -mfpu=neon -mfloat-abi=hard -pthread -Wl,-q -Wl,--no-enum-size-warning \
  -Wl,--defsym=__sce_headroom=0x20000 \
  -o app.elf host.o managed/*.o \
  $SDK/libbootstrapperdll.Llvm.o $SDK/libRuntime.Llvm.a $SDK/libEmulatedExceptionHandling.a \
  $SDK/libstandalonegc-disabled.Llvm.a $SDK/libSystem.Native.a $SDK/libaotminipal.a -lm
vita-elf-create app.elf app.velf
vita-make-fself -c app.velf eboot.bin
vita-mksfoex -s TITLE_ID=ABCD00001 "App" param.sfo
vita-pack-vpk -s param.sfo -b eboot.bin app.vpk
```

`__sce_headroom` makes the linker leave at least 128 KB of addresses between the code and the data. `vita-elf-create` puts the tables of the imports there, directly after the code. The imports of all libraries of VitaSDK together take 76 KB. The room takes no space in the file. Without it, the gap depends on the size of the code, and `vita-elf-create` stops with "Cannot allocate ... bytes for SCE data" when it is too small. VitaSDK has the symbol since August 2026. An older linker ignores it.

`-pthread` links all of pthread-embedded. Without it, libgcc's emulated thread locals and libstdc++'s thread-local destructors find no threads: all threads share the same thread locals, and the runtime is not told when a thread exits.

Thread locals are emulated (`-femulated-tls`) in the runtime and in the managed code, as in VitaSDK's gcc. Native TLS does not work: ILC declares the runtime's thread locals as external, so clang accesses them with initial-exec relocations, which vita-elf-create rejects. It also needs the TLS template in the first segment, where GNU ld does not put it, and Vita3K does not set up the TLS of an image.

clang uses 32-bit enums and VitaSDK uses short enums. No structure that crosses between the two has an enum field, so the linker warning about it is turned off.

## Host requirements

The host is a regular VitaSDK application that calls the managed exports.

- Set `sceUserMainThreadStackSize` to a real stack size, for example 256 KB. The runtime gives each thread a shadow stack of the same size as its native stack and checks managed code against both. Threads that run managed code need a real stack too; the default of pthread-embedded is 32 KB.
- Size the memory blocks. newlib's heap, where the runtime allocates its native objects, is a block of `_newlib_heap_size_user` bytes (128 MB by default). The runtime allocates a second block of `_nativeaot_memory_size` bytes (64 MB by default) at startup for the GC heap, the shadow stacks and the frozen objects of the managed libraries. Define either as an `unsigned int` in the host to change it. The system backs both blocks in full from startup.
- Run managed code on the three user cores. The runtime stops the process when a thread on the system core calls into managed code.
- Give threads that run managed code a priority number above 64 (a lower priority than the memory barrier threads, see [Threads](#threads)). The runtime stops the process when a thread with priority 64 or a lower number calls into managed code.
- A thread that has run managed code may exit if it is a pthread. A thread made with `sceKernelCreateThread` must never exit afterwards: it does not run the thread-specific destructors, so the runtime is not told when it exits, and the next GC would read the freed thread.

## Memory

The PS Vita has no mmap. It cannot map memory at a chosen address, and it backs a memory block when it allocates it, so there is no reserved but unbacked memory. The runtime therefore manages one `SCE_KERNEL_MEMBLOCK_TYPE_USER_RW` block like the window of Horizon: reserving and committing mark pages in a bitmap, committing also zeroes them, and decommitting and releasing unmark them. This keeps the model the GC expects (large aligned reservations, commits and releases of parts of them) at the cost of backing the whole block from startup: the system cannot take decommitted pages back. One memory block per reservation would back each reservation in full (the GC reserves 48 MB of segments at startup) and could not release part of one.

The GC sees the block as all of the physical memory, so its memory load is the committed part of the block. A decommitted page stays accessible, so the guard pages of the shadow stacks do not fault. The stack checks of the managed code still find an overflow.

## Threads

The Cortex-A9 orders memory weakly, and the runtime needs a process-wide memory barrier to suspend threads for the GC. The PS Vita can neither interrupt the threads of a process nor change the protection of its memory, which other systems use for this. Instead, the runtime starts a thread on each user core at the highest user priority (64). A barrier wakes the three and waits for them: each preempts the thread on its core, and the context switch orders the memory accesses of that thread. So, unlike on Horizon, managed code can run on all user cores. A thread at priority 64 or a higher one is not preempted, though, so its stores would not be ordered and the barrier would wait until it blocks.

On the PS Vita a lower number is a higher priority, and user threads have 64 to 191. A thread can only run managed code if its priority number is above 64: the runtime checks `sceKernelGetThreadCurrentPriority()` when a thread attaches, and stops the process with a message if the thread would not be preempted. The threads of the runtime have a priority that passes:

| Thread | Priority |
| --- | --- |
| Memory barrier threads, one per user core | 64 |
| The finalizer and other background work (`PalStartBackgroundWork`) | 159 |
| Threads created by `System.Threading.Thread` and the thread pool (`SystemNative_CreateThread`) | 159 |

The last two are pthreads that do not set a priority, and pthread-embedded maps its default scheduling priority (160) to 159 in the Vita's scale. Threads that the host creates with `sceKernelCreateThread` have the priority that the host passes. A host thread that calls into managed code must have a number above 64, which includes the main thread: if the host changed its priority to 64 or lower, the runtime stops at the first call.

pthread-embedded runs the thread-specific destructors when a pthread exits, so the runtime detaches a pthread that exits.

## Limitations

- There are no signals. A hardware fault ends the process. The compiler checks null references, integer division and stack overflow explicitly.
- The runtime does not map executable data pages, so there are no delegate thunks. `Marshal.GetFunctionPointerForDelegate` throws `PlatformNotSupportedException`. Use `UnmanagedCallersOnly` function pointers instead.
- System.Native only has what the core managed libraries need. An API that needs more fails to link.
- Each access of managed code to a thread local of the runtime, such as the stack limits and the pending exception, calls `__emutls_get_address`.
- The runtime sleeps for 1 ms whenever it yields, for example while it waits for another thread to reach a GC safe point, so that threads of a lower priority make progress. It does not rely on `sched_yield`.
- pthread-embedded waits on conditions with `CLOCK_REALTIME` whatever clock they were given, so the runtime and System.Native use that clock for the conditions they create. Changing the system time can shorten or lengthen a timed wait.
- There is no EventPipe and no crash dump.
- The port has run in Vita3K, not yet on hardware.

## Run in Vita3K

Install the system firmware once with `Vita3K --firmware PSVUPDAT.PUP`. Extract the `.vpk` into `ux0/app/<TITLE_ID>` of Vita3K's data directory, then run `Vita3K --frontend sdl -l 0 -r <TITLE_ID>`. The log shows `sceClibPrintf` at the info level and the standard streams at the trace level (`-l 0`). The SDL frontend keeps running after the application exits.
