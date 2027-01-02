# NativeAOT-LLVM on Wii U

The experimental `wiiu` target builds for Espresso with devkitPPC and WUT. It uses the [Wii big-endian managed layout](nativeaot-llvm-wii.md#powerpc-code-generation). The PAL uses WUT for stack bounds, thread cleanup, affinity and debug output.

## Build the SDK

Install devkitPro with devkitPPC, WUT and the Wii U tools. Set `DEVKITPRO`, put the devkitPPC and tools binaries on PATH, and use the clang and LLVM tools described in the [Wii build](nativeaot-llvm-wii.md).

```bash
eng/embedded/build-embedded-sdk.sh wiiu --runtime-only
bash eng/embedded/test-powerpc.sh wiiu
eng/embedded/build-embedded-sdk.sh wiiu --managed-only
```

On a clean checkout, run the managed build commands printed by the last step, then repeat it. They select `/p:IsBigEndian=true` and the offsets from `wiiu.arm.Release`. The output is `artifacts/bin/coreclr/wiiu.arm.Release/aotsdk`.

## Compile and link an application

Follow the [console object output](nativeaot-llvm-embedded.md#console-object-output) instructions with `--targetarch:powerpc` and `--codegenopt:LlvmConsole=wiiu`. Link the staged objects with a WUT host that initializes the runtime.

```bash
SDK=$PWD/artifacts/bin/coreclr/wiiu.arm.Release/aotsdk

powerpc-eabi-gcc -specs="$DEVKITPRO/wut/share/wut.specs" -mcpu=750 -meabi -mhard-float \
  -o app.elf host.o managed/*.o "$SDK/libbootstrapperdll.Llvm.o" -L"$SDK" \
  -lRuntime.Llvm -lEmulatedExceptionHandling -lstandalonegc-disabled.Llvm \
  -lSystem.Native -laotminipal -lstdc++compat -L"$DEVKITPRO/wut/lib" -lwut -lm
powerpc-eabi-objcopy -R .note.GNU-stack app.elf clean.elf
elf2rpl clean.elf app.rpx
```

The objcopy step removes an empty section that can prevent elf2rpl from calculating section offsets. CI links a native stack and paired-single probe and converts it to RPX. A managed application still needs validation on a console or emulator.

## Host requirements

- The runtime pins managed threads to CPU 1 so the single-core process-wide barrier is valid. Leave their affinity unchanged. The runtime exposes one logical processor and uses a mutex for 64-bit atomics.
- Reserve WUT thread-specific slots 12 and 13 for emulated TLS and the previous cleanup callback. Preserve the cleanup callback when installing another hook.
- The flat GC window defaults to 128 MiB. Define `uint32_t _nativeaot_memory_size` to change it, or supply `void* _nativeaot_memory_reserve(size_t size, size_t alignment)` to place the block.

## Sockets

`System.Native` uses nsysnet through the socket functions of WUT, which starts the network before `main`. A wait looks at the sockets and then sleeps for 1 to 8 ms.

| Program | File | More than without |
| --- | --- | --- |
| `Console.WriteLine` only | 1.10 MB | |
| A `TcpListener` and a `TcpClient` | 1.94 MB | 0.83 MB |
| An `HttpClient`, and a `TcpListener` that answers it | 5.29 MB | 4.19 MB |

What does not work:

- IPv6, TLS (`https`), sockets of the file system (`AF_UNIX`), raw sockets and `NetworkInterface`.
- More than 32 sockets at the same time.
- `RandomNumberGenerator` and `Guid.NewGuid`, and so the parts of `HttpClient` that need them, such as `MultipartFormDataContent` without a boundary of your own. WUT has no secure random source.

`eng/pipelines/runtimelab/smoke-test-console-sockets` passes in Cemu, over the loopback address and without its test of a refused connection, on which Cemu stops ([issue #928](https://github.com/GerardSmit/runtimelab/issues/928)). Nobody has run it on a console.
