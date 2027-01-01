# Coprocessor experiment

Compile one fixed four-sample C# mixer to an independent object. The native
caller supplies valid buffers and owns synchronization. ILC emits just the
chosen method. LLVM optimizes away the wrapper and unused runtime plumbing.
The build rejects remaining calls, globals and unresolved symbols.
The kernel cannot allocate, throw or accept managed references.

This compiles one method and no app, so it calls ILC itself. Use LLVM tools on PATH,
ILC set to the console compiler and SDK set to the matching aotsdk directory.

~~~bash
q=eng/embedded/package-smoke/tests/Coprocessor
export OUT="$PWD/artifacts/coprocessor/nds"
dotnet build "$q/Coprocessor.csproj" -c Release --artifacts-path "$OUT/managed" -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false
dll="$OUT/managed/bin/Coprocessor/release/Coprocessor.dll"
bash "$q/build.sh" nds "$dll" "-r:$SDK/llvm/*.dll" "-r:$SDK/framework/*.dll"
bash "$q/link-nds.sh"
~~~

The standalone DS ROM replaces the usual ARM7 service image. It uses a Calico
mailbox, a single cache-aligned shared block and synchronous PXI replies.
It does not install a second managed runtime or provide normal audio/input services.
Inspect smoke_result with app.elf symbols. In melonDS all 65,536 samples matched
the ARM9 reference (100). The kernel occupied 92 bytes. Over 256 blocks,
elapsed_ticks was 37,834 including cache maintenance, local_ticks was 10,946
and ipc_ticks for empty round trips was 4,602. Keep this synchronous kernel
local. Testing overlap would require independent work and multiple buffers.

For the PSP instruction-set check, select the PSP SDK first and reuse the DLL.

~~~bash
export OUT="$PWD/artifacts/coprocessor/psp"
bash "$q/build.sh" psp "$dll" "-r:$SDK/llvm/*.dll" "-r:$SDK/framework/*.dll"
clang -target mipsel-none-elf -march=mips2 -mno-abicalls -msoft-float -G0 -ffreestanding -O2 -c "$q/check-mips.c" -o "$OUT/check.o"
ld.lld -static -e _start "$OUT/check.o" "$OUT/mix.o" -o "$OUT/check"
qemu-mipsel "$OUT/check"
~~~

The 132-byte MIPS II kernel passed the same sample count with exit code zero.
This checks CPU code only. PSP Media Engine startup, shared memory and
dispatch still require a platform driver and hardware validation.
