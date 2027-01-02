# Building the NativeAOT-LLVM runtime for Horizon (Nintendo 3DS)

Horizon is the OS of the Nintendo 3DS: an ARM11 MPCore (ARMv6K, VFPv2) with 64 MB of application memory. ILC emits native objects and devkitARM links them with the Horizon runtime and libctru into a homebrew `.3dsx`.

The runtime uses the workstation GC without concurrent collections, the portable helpers and emulated exception handling. Its OS layer sits on newlib and libctru. Horizon is one of the [embedded platforms](nativeaot-llvm-embedded.md), which share most of that layer. The managed libraries are the linux-arm ones, built with the LLVM flavor.

## Prerequisites

- devkitPro with devkitARM and libctru. Set `DEVKITPRO` to its installation, as devkitPro's installer does.
- clang and the LLVM tools, at least as new as the LLVM that the JIT is built with, so that clang reads the bitcode that ILC writes. The script takes them from `LLVM_BIN`, or else from the `PATH`. Apple's clang cannot read that bitcode.
- cmake, ninja and python3.
- An ILC with the LLVM backend for the build machine.

## Build the SDK

Run the following from the repository root.

```bash
./eng/embedded/build-embedded-sdk.sh horizon
```

The script sources `eng/embedded/horizon/env.sh`, which checks `DEVKITPRO` and sets `DEVKITARM`. It builds the runtime into `artifacts/obj/coreclr/horizon.arm.Release` and installs it. It then copies the linux-arm managed libraries next to it. It stops if they are missing or not built with the runtime's offsets (`AsmOffsets.cs`, compared by hash with the `.nativeaot-flavor` stamp that the build of CoreLib writes) or for another byte order, and prints the commands that build them. The managed libraries need the offsets of the Horizon runtime, and `NativeAotLlvmAsmOffsets` points System.Private.CoreLib at that file, so that the offsets of a regular linux-arm build are not touched. On a clean checkout, run the printed commands, which look like this, then run the script again:

```bash
./build.sh clr.nativeaotlibs -a arm -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmAsmOffsets=$PWD/artifacts/obj/coreclr/horizon.arm.Release/nativeaot/Runtime/Llvm/AsmOffsets.cs
./build.sh libs.sfx -a arm -os linux -c Release /p:NativeAotLlvm=true /p:NativeAotLlvmAsmOffsets=$PWD/artifacts/obj/coreclr/horizon.arm.Release/nativeaot/Runtime/Llvm/AsmOffsets.cs
./eng/embedded/build-embedded-sdk.sh horizon
```

The managed libraries land in the linux-arm output directories, so they replace the ones of a regular linux-arm build.

Set `MANAGED_ARTIFACTS` to the `artifacts` directory of another checkout to take the managed libraries from there, and `JOBS` to change the number of parallel compile jobs (the number of CPUs by default).

System.Security.Cryptography comes from the browser build of this repository instead: its hashes are managed, and `RandomNumberGenerator` goes through System.Native, where the Unix build would load OpenSSL at run time. The script stops if it is missing and prints the command that builds it.

## SDK layout

Everything is in `artifacts/bin/coreclr/horizon.arm.Release/aotsdk`.

| Path | Contents |
| --- | --- |
| `libRuntime.Llvm.a` | The runtime and the workstation GC. |
| `libEmulatedExceptionHandling.a` | Exception dispatch for `LlvmExceptionHandlingModel=emulated`. |
| `libstandalonegc-disabled.Llvm.a` | Turns off loading a standalone GC. |
| `libSystem.Native.a` | The part of System.Native that the managed libraries need on Horizon. |
| `libaotminipal.a` | Platform helpers used by the runtime and System.Native. |
| `libbootstrapperdll.Llvm.o` | Startup code for a library that the host calls into. |
| `llvm/` | System.Private.CoreLib and the other private managed libraries. |
| `framework/` | The framework assemblies. |

The other files are built for completeness and are not needed to link an application.

## Compile and link an application

Pass ILC the usual arguments for a native library, with these target arguments:

```text
--targetos:linux
--targetarch:arm
--codegen:llvm
--codegenopt:LlvmConsole=horizon
--codegenopt:ObjectWriter=native
--codegenopt:LlvmExceptionHandlingModel=emulated
--nativelib
--stacktracedata:none
--export-unmanaged-entrypoints
--generateunmanagedentrypoints:System.Private.CoreLib,HIDDEN
--directpinvoke:libSystem.Native
--resilient
```

Reference the assemblies in `llvm/` and `framework/`, and initialize `System.Private.CoreLib`, `System.Private.StackTraceMetadata`, `System.Private.TypeLoader` and `System.Private.Reflection.Execution` with `--initassembly`. Turn on invariant globalization, since there is no ICU. The SDK targets pass `--generateunmanagedentrypoints` and `--resilient` by default. Without the first, the runtime's exception helpers are missing at link time.

Stage the objects in `managed/` as described under [console object output](nativeaot-llvm-embedded.md#console-object-output).

Link with devkitARM, then turn the ELF into a `.3dsx`:

```bash
arm-none-eabi-g++ -specs=3dsx.specs -march=armv6k -mtune=mpcore -mfloat-abi=hard -mtp=soft \
  -Wl,--no-enum-size-warning -o app.elf host.o managed/*.o \
  $SDK/libbootstrapperdll.Llvm.o $SDK/libRuntime.Llvm.a $SDK/libEmulatedExceptionHandling.a \
  $SDK/libstandalonegc-disabled.Llvm.a $SDK/libSystem.Native.a $SDK/libaotminipal.a \
  -L$DEVKITPRO/libctru/lib -lctru -lm
3dsxtool app.elf app.3dsx
```

clang uses 32-bit enums and devkitARM uses short enums. No structure that crosses between the two has an enum field, so the linker warning about it is turned off.

3DSX can only relocate aligned words. With stack traces disabled, ILC pads the start of each outlined exception record as needed and uses the wide encoding for multiple clauses. All profiles use the same direct `3dsxtool` command.

Minimal uses Thumb-1 for eligible methods. LLVM aligns direct Thumb calls before placing literal pools and resolving branch distances. ARM callers retain direct calls that the linker can convert to BLX. The linked ELF needs no relocation filtering or veneer stripping.

With stack trace data enabled, ILC pads inline records after the GC map and after the extended header where needed. Bit 31 of the extended frame slot count identifies this encoding. The managed exception reader and the native stack walker both understand it. Rebuild the 3DS SDK and CoreLib together with ILC before using this format. Older SDKs cannot read the new records.

## Host requirements

The host is a regular libctru application that calls the managed exports.

- Set `__ctru_heap_size` and `__ctru_linear_heap_size`. Otherwise libctru gives all free memory to its heaps and the runtime cannot commit any. The runtime allocates its native objects from the libctru heap. The address space above that heap holds the GC heap, the shadow stacks of the threads and the frozen objects of the managed libraries.
- Set `__stacksize__` to a real stack size, for example 256 KB. The runtime gives each thread a shadow stack of the same size as its native stack and checks managed code against both.
- Run managed code on core 0 only, from the main thread or from threads created on core 0 by libctru or pthreads (the default). The runtime has no way to order memory across cores, so it stops the process when a thread on another core calls into managed code.
- A thread that the host created and that has run managed code must never exit. libctru does not run the destructors of thread locals, so the runtime is not told when such a thread exits, and the next GC would read the freed thread. The threads that the runtime creates (`new Thread(...)`, the thread pool) are detached when they return.

## Sockets

`System.Native` uses the `soc` service through libctru. It calls `socInit` with a buffer of 1 MB at the first use, unless the app has done that itself.

libctru has one session with the service, which takes one call at a time. A call that waits in the service, such as `poll` with a timeout, would stop the sockets of all other threads. So every socket is in the mode that does not block. A wait looks at the sockets and then sleeps for 1 to 8 ms, also for the calls that block for the app. A name that `Dns` looks up still stops the other calls until the answer is there.

| Program | File | More than without |
| --- | --- | --- |
| `Console.WriteLine` only | 1.47 MB | |
| A `TcpListener` and a `TcpClient` | 2.51 MB | 1.04 MB |
| An `HttpClient`, and a `TcpListener` that answers it | 6.60 MB | 5.14 MB |

What does not work:

- IPv6, TLS (`https`), sockets of the file system (`AF_UNIX`), raw sockets and `NetworkInterface`.
- `SO_KEEPALIVE`, and the network interface for multicast. `Socket.Available` is at most 1024.

`eng/pipelines/runtimelab/smoke-test-console-sockets` passes in Azahar, over the loopback address. It also passes with a wrapper that lets only one call into the service at a time, which Azahar itself does not do. Nobody has run it on a console.

## Limitations

- There are no signals. A hardware fault ends the process. The compiler checks null references, integer division and stack overflow explicitly.
- Horizon cannot map executable data pages, so there are no delegate thunks. `Marshal.GetFunctionPointerForDelegate` throws `PlatformNotSupportedException`. Use `UnmanagedCallersOnly` function pointers instead.
- System.Native only has what the core managed libraries need. An API that needs more fails to link.
- `RandomNumberGenerator` and `Guid.NewGuid` take their bytes from the SSL service of the console (`ssl:C`). Without that service they throw `CryptographicException`.
- libctru turns on flush-to-zero and default NaN for every thread, so subnormal values become zero and NaN payloads are lost. Do not clear them: outside this mode, the VFP11 relies on support code to handle subnormal values.
- There is no EventPipe and no crash dump.
- Horizon does not time-slice threads, and a zero sleep only lets threads of the same priority run. The runtime and the GC sleep for 1 ms whenever they yield, for example while waiting for another thread to reach a GC safe point or to release a GC lock, so that threads of a lower priority make progress.
