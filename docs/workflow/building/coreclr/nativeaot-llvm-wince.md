# Building the NativeAOT-LLVM runtime for Windows CE

The target is Windows CE 4.2 or later on ARM, which includes Pocket PC 2003, Windows Mobile 2003, 5 and 6. It was developed in an emulator, which also needed [patches](#the-emulator), and has run on [one device](#tests-on-a-device). To make an app, see [Making an app for a console](../../../using-nativeaot/consoles.md#windows-ce).

## Requirements of the device

- **Windows CE 4.2.** The program only loads on that version or later.
- **ARMv4T.** The code has ARM instructions of the ARM920T and no floating-point instructions ([unless you ask for them](#vfp)), so it also runs on the later XScale and ARM11 processors. The StrongARM of the first Pocket PCs lacks the `BX` instruction.
- **Memory for the program itself and the GC heap.** The smoke test of the MSBuild SDK has an `.exe` of 1.5 MB, and one that uses more of .NET 2 to 3 MB.

## How the program is made

LLVM can't write ARM instructions to COFF objects: its COFF support is for Thumb code only. All objects are therefore ELF, and the PE file is made at the end:

1. `ld.lld` links a static ELF program for address `0x10000`, where Windows CE loads every program. `eng/embedded/wince/sdk/pe-header.S` has the headers of a PE file and the table of the imported functions, and `wince.ld` puts them at the start.
2. `llvm-objcopy -O binary` writes the contents of its memory, which is the PE file.

No compiler or library of Microsoft is used. The C library is newlib, as Debian and Ubuntu package it. The files in `eng/embedded/wince/sdk` connect it to `coredll.dll`: the start of the program, memory, threads, files, time and the output for a debugger. `wince.h` declares the functions of `coredll.dll` that they use, with the prefix `ce_`.

`imports.inc` lists the functions that the program imports, with their ordinals. Programs for Windows CE import `coredll.dll` by ordinal, because some versions have no names for them. The numbers come from the list of mingw-w64, and are the same in Windows CE 4.2 and Windows Mobile 5.

Three differences between the calling convention of Windows CE and that of our code matter:

- Windows CE aligns the stack to 4 bytes, and our code needs 8. The program, its threads and its window procedure start in a stub of `start.S` that aligns the stack. Other callbacks need such a stub too.
- It passes a 64-bit argument in any pair of registers, and our code in an even one. No imported function has a 64-bit argument. A `DllImport` with one after an odd number of 32-bit arguments needs two 32-bit arguments in its place, the low half first.
- `wchar_t` has 16 bits. Our C code uses `WCHAR` of `wince.h` for that, and UTF-8 for its own text.

## Memory

Up to version 5, Windows CE gives a process 32 MB of addresses for its program, DLLs, stacks and heaps. Microsoft documents one exception: `VirtualAlloc` with `MEM_RESERVE`, `PAGE_NOACCESS` and 2 MB or more reserves addresses in an area that all processes share. The GC reserves 32 MB in that way, or less if there is no room, down to 4 MB, and commits the pages that it uses. `ConsoleMemorySize` changes the 32 MB.

`Main` runs on a thread with a stack of 256 KB (`ConsoleStackSize`). With the `OutputType` `WinExe`, that is the first thread, whose stack size is in the headers of the program. Threads that C# starts also have 256 KB.

## Windows CE 5.0 and 6.0 on ARM11

Such as the Zune players. **No program of ours has run on one.** This is what we checked without a device:

| Subject | Result |
| --- | --- |
| Imports | The `coredll.dll` of all four Zune models has every function of `imports.inc` under the same number, according to public lists of its exports. That does not show that the window functions work there. An app that draws itself can use a host of its own |
| Headers | The machine type and version are those of Pocket PC 2003. The entry point is ARM code |
| Thread locals | The address of the table of a thread is the same in Windows CE 6.0 |
| Unaligned access | The code makes none, so the settings of the processor don't matter |
| Atomics | They take a critical section and have no instructions of ARMv6 |

Starting the program is up to the tools of the user.

### VFP

The ARM11 has floating-point instructions. `<IlcInstructionSet>vfp2</IlcInstructionSet>` in the project, or `-p:IlcInstructionSet=vfp2` for `dotnet publish`, lets the C# code use them. This is what it changed in a test app, with `OptimizationPreference` `Speed`:

| Code | Instructions with VFP |
| --- | --- |
| Products of `float` matrices | 23 times fewer |
| A loop with `double` | 32 times fewer |
| `Math.Sin` | 1.1 times fewer |
| Sorting, strings and collections | 0 to 4% fewer |
| Size of the `.exe` | 0.5% smaller |

These are counts from an emulator, and not times on a device, where a VFP instruction takes longer than most others. Code for an ARMv6 processor had at most 6% fewer instructions than this, and its atomic instructions don't work together with the critical section of the runtime, so the other instructions are those of ARMv5TE. The C library and the runtime stay without VFP, and so does the C code of the app, which `NativeCompileArgs` can change.

We don't know whether every device keeps the VFP registers of a thread when another one runs, or how each one handles very small numbers (denormals). Test an app without `vfp2` first.

## Build the SDK

Install clang and lld, `gcc-arm-none-eabi` and `libnewlib-arm-none-eabi`. `eng/embedded/wince/ci-setup.sh` does that on Ubuntu. Then run from the repository root:

```bash
LLVM_BIN=/usr/lib/llvm-22/bin ./eng/embedded/build-embedded-sdk.sh wince
```

The [general page](nativeaot-llvm-embedded.md) describes the managed libraries that it needs. The result is in `artifacts/bin/coreclr/wince.arm.Release/aotsdk`. Its `wince` directory has the C library with its headers and licenses, the linker script and the PE headers, so that publishing an app needs only LLVM.

## The emulator

`eng/embedded/emulator/wince.sh` builds [PocketHLE](https://github.com/j92580498-max/PocketHLE) from a pinned commit. It implements `coredll.dll` itself, so no ROM of a device is needed. The emulator images of Microsoft have a license that each user has to accept, and may not be added to the repository, a cache or an artifact.

PocketHLE was made for games, and differs from Windows CE in ways that matter to us. The patches in `eng/embedded/emulator/wince-pockethle` change that. Each says at its top what Windows CE documents, and what still differs.

| Patch | Subject |
| --- | --- |
| `1-threads` | Stacks, thread-local values, waits and critical sections |
| `2-errors` | `GetLastError` and `CeGenRandom` |
| `3-memory` | `VirtualAlloc` and the 32 MB of a process |
| `4-files` | Opening, cutting and removing files, and their times |
| `5-date` | The current date |
| `6-sockets` | TCP, `select` and sockets that wait, on the network of the host itself |

A test that passes there shows that the program follows the documentation as we read it. It does not show that it works on a device. These are the largest gaps:

- Threads only switch when they wait, so a mistake that needs an interruption at another moment does not show.
- Its text field shows only the last text, so the emulator cannot show that the output of the default host scrolls.
- The speed and the cache of a real processor are not there.

CI publishes an app and the package smoke tests, runs them in this emulator, and checks that all instructions are in ARMv4T.

## Sockets

`eng/embedded/wince/sdk/socket.c` has the BSD sockets for C code, on the Winsock of the system. It loads `ws2.dll` at the first use, so a program without sockets does not import it, and a device without it gives `SocketError.NetworkDown`. `System.Native` uses them through `src/native/libs/System.Native/embedded/pal_networking.c`, which is for all consoles. Its event loop is one thread in `poll`, for at most 63 sockets at a time.

Only what a program uses ends up in it. Measured with a release build:

| Program | File | More than without |
| --- | --- | --- |
| `Console.WriteLine` only | 1.38 MB | |
| A `TcpListener` and a `TcpClient` | 2.41 MB | 1.04 MB |
| An `HttpClient`, and a `TcpListener` that answers it | 6.63 MB | 5.25 MB |
| An `HttpClient` for `https` | 6.58 MB | 5.20 MB |

After one request, the managed heap had 28 KB more in the second program and 150 KB more in the third. Windows CE up to version 5 gives a program 32 MB for its code, stacks and C memory together.

What does not work:

- IPv6, sockets of the file system (`AF_UNIX`) and `NetworkInterface`.
- The network interface that a datagram came from (`ReceiveMessageFrom`), and the times and the count of TCP keep-alive.

`eng/pipelines/runtimelab/smoke-test-console-sockets` tests it on the device itself: blocking calls, timeouts, `Poll` and `Select`, 2.4 MB over four connections at once, a refused connection, UDP, cancellation, `Dns`, and `HttpClient`. It ran in the emulator only.

## TLS

`SslStream`, and with it `https` in `HttpClient`, uses [Mbed TLS](https://github.com/Mbed-TLS/mbedtls) 4.1, a branch with security fixes until March 2029. The build downloads a pinned release and compiles the parts for a client. The native side, `src/native/libs/System.Native/embedded/pal_tls.c`, works on buffers and knows nothing of sockets or of Windows CE. The managed side is in the `*.MbedTls.cs` files of `System.Net.Security` and `System.Security.Cryptography`, which the build takes with `-p:UseMbedTls=true`. `EMBEDDED_TLS=true` in the `env.sh` of a platform turns it on. The platform needs sockets and a secure random source, here `CeGenRandom`. If that source fails, so does the connection.

What it costs:

- **Code:** 0.14 MB in a program with `HttpClient`, also if it only uses `http`, because `HttpClient` refers to `SslStream`. A program without either does not change.
- **Memory:** 34 KB of C memory for each connection, most of it for the largest record that a server may send.
- **Time:** in instructions of an ARM920T, counted for the C code in an emulator:

  | | TLS 1.3, RSA | TLS 1.2, RSA | TLS 1.3, ECDSA |
  | --- | --- | --- | --- |
  | Handshake | 25 million | 24 million | 39 million |
  | Check of a chain of three RSA certificates | 9 million | 9 million | 9 million |
  | 200 KB of data | 51 million | 50 million | 51 million |

What does not work:

- Servers (`AuthenticateAsServer`), certificates of the client, and resuming a session.
- Private keys, the public key of a certificate as an object, PFX files and `X509Store`.
- A check whether a certificate was revoked. A program that asks for it gets `RevocationStatusUnknown`, and the connection fails.
- Certificates with name constraints marked as critical. They are refused.

`eng/pipelines/runtimelab/smoke-test-console-https` tests it against `eng/embedded/emulator/tls-server.py`, a server on the same computer with certificates that the script makes. It connects with TLS 1.2 and 1.3, RSA and ECDSA, and sends and receives up to 200 KB. A wrong name, a certificate that has expired or is not valid yet, an unknown root, a false root with the name of the right one, a certificate for other use, and no list of trusted certificates all have to fail. It ran in the emulator only.

## Tests on a device

Two programs ran on an ASUS MyPal A620 with Pocket PC 2003, both published with `-r wince`:

- **A test program:** its 10 checks passed. They cover a function of `coredll.dll` by ordinal, a caught exception, generics and LINQ, floating point, 64-bit division, a collection after 2000 blocks of 4 KB, three threads with `Interlocked`, `Task.Run` and `Task.Delay`, a file, and the clock. Its output scrolled in the window of the default host.
- **The [console game](../../../../samples/ConsoleGame).**

Nothing else has run on a device: no other version of Windows CE, no other processor, no long run, and none of the larger tests of CI.

## Not supported

Processes, file locks, symbolic links, time zones, icons and resources. Exceptions of the processor, such as an invalid memory access in C code, end the program.
