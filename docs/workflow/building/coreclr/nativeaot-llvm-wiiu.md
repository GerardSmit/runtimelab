# NativeAOT-LLVM on Wii U

The experimental `wiiu` target builds for Espresso with devkitPPC and WUT. It uses the [Wii big-endian managed layout](nativeaot-llvm-wii.md#big-endian-arm-code-on-powerpc). The PAL uses WUT for stack bounds, thread cleanup, affinity and debug output.

## Build the SDK

Install devkitPro with devkitPPC, WUT and the Wii U tools. Set `DEVKITPRO`, put the devkitPPC and tools binaries on PATH, and use the clang and LLVM tools described in the [Wii build](nativeaot-llvm-wii.md).

```bash
eng/embedded/build-embedded-sdk.sh wiiu --runtime-only
bash eng/embedded/test-powerpc.sh wiiu
eng/embedded/build-embedded-sdk.sh wiiu --managed-only
```

On a clean checkout, run the managed build commands printed by the last step, then repeat it. They select `/p:IsBigEndian=true`, `/p:NativeAotLlvmEmbeddedPlatform=wiiu` and the offsets from `wiiu.arm.Release`. The output is `artifacts/bin/coreclr/wiiu.arm.Release/aotsdk`.

## Compile and link an application

Use the [Horizon ILC options and initialization assemblies](nativeaot-llvm-horizon.md#compile-and-link-an-application) with `--targetarch:armeb` and `--codegenopt:Target=armebv7-unknown-linux-gnueabihf`. Compile each module into its own object in `managed/`. Link those objects with a WUT host that initializes the runtime and calls the managed entry point.

```bash
SDK=$PWD/artifacts/bin/coreclr/wiiu.arm.Release/aotsdk
mkdir -p managed
clang --target=powerpc-unknown-eabi -mcpu=750 -mhard-float -femulated-tls -O2 \
  -ffunction-sections -fdata-sections -Wno-override-module -c module.bc -o managed/module.o
powerpc-eabi-gcc -specs="$DEVKITPRO/wut/share/wut.specs" -mcpu=750 -meabi -mhard-float \
  -o app.elf host.o managed/*.o "$SDK/libbootstrapperdll.Llvm.o" -L"$SDK" \
  -lRuntime.Llvm -lEmulatedExceptionHandling -lstandalonegc-disabled.Llvm \
  -lSystem.Native -laotminipal -lstdc++compat -L"$DEVKITPRO/wut/lib" -lwut -lm
powerpc-eabi-objcopy -R .note.GNU-stack app.elf clean.elf
elf2rpl clean.elf app.rpx
```

The objcopy step removes an empty section that can prevent elf2rpl from calculating section offsets. CI links a native stack and [SIMD](nativeaot-llvm-embedded.md#simd) probe and converts it to RPX. A managed application still needs validation on a console or emulator.

## Host requirements

- The runtime pins managed threads to CPU 1 so the single-core process-wide barrier is valid. Leave their affinity unchanged. The runtime exposes one logical processor and uses a mutex for 64-bit atomics.
- Reserve WUT thread-specific slots 12 and 13 for emulated TLS and the previous cleanup callback. Preserve the cleanup callback when installing another hook.
- The flat GC window defaults to 128 MiB. Define `uint32_t _nativeaot_memory_size` to change it, or supply `void* _nativeaot_memory_reserve(size_t size, size_t alignment)` to place the block.
