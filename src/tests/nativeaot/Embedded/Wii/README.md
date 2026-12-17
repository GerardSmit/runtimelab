# Wii smoke tests

Tests of the Wii port ([build document](../../../../../docs/workflow/building/coreclr/nativeaot-llvm-wii.md)). CI builds and links the native probes. The managed test needs a console or an emulator.

## PowerPC link test

After building a runtime, run `bash eng/embedded/test-powerpc.sh <os>` with `wii`, `gamecube` or `wiiu`. It links `PowerPC.cpp` with that SDK, checks the disassembly for paired-single arithmetic and converts the executable to DOL or RPX. CI runs the link test without booting the executable.

## Atomics link test

`atomics8.c` uses every 64-bit atomic operation that clang turns into a library call on the Broadway. `eng/embedded/wii/test-runtime.sh` compiles it, checks that it calls each `__atomic_*_8` function and that it fails to link without the runtime, then links it with `libaotminipal.a` and checks that the functions come from there as weak definitions. The build-only CI job runs it after the runtime build (it needs only devkitPPC and clang):

```bash
eng/embedded/build-embedded-sdk.sh wii --runtime-only
eng/embedded/wii/test-runtime.sh
```

The program also checks the results of the operations, so the DOL it links to can run in Dolphin: it prints `PASS atomics8` and returns 0.

## Managed smoke test

`WiiSmoke.cs` is a plain C# file without a project, so that it builds with the SDK like any other application. It exports `wii_smoke_run`, which runs these tests and returns the number that failed:

| Test | What it checks |
| --- | --- |
| `IsBigEndian` | `BitConverter.IsLittleEndian` is false when the process is ARM, as reported by the shared ARM32 CoreLib build. |
| `ByteOrder` | `BinaryPrimitives`, `BitConverter`, `MemoryMarshal`, overlaid struct fields, the UTF-16 bytes of a string, the encodings and `Guid` bytes. |
| `StaticData` | Array initializers, `u8` literals and `ReadOnlySpan` data of every element size, which ILC stores in the byte order of the target. |
| `Formatting` | Number, `decimal`, `BigInteger`, date and composite formatting, and parsing. |
| `Resource` | Reads the embedded resource `WiiSmoke.txt`. |
| `ThreadsThenGC` | Threads that allocate and return, then collections: a thread that returns must be detached. |
| `StackBounds` | Threads with several stack sizes (the runtime records the size a thread asked for) run `EnsureSufficientExecutionStack` and recurse. |
| `ThreadLocals` | `ThreadStatic` values of the main thread and of four threads (the Wii emulates thread-locals). |
| `Interlocked64` | `Interlocked` on `long`, from one thread and from four threads that add concurrently. |

To run it in [Dolphin](https://dolphin-emu.org):

1. Compile the file with csc and the resource, then compile it with ILC and the SDK, with the arguments of the build document and `--export-unmanaged-entrypoints`:

   ```bash
   csc -target:library -out:WiiSmoke.dll -resource:WiiSmoke.txt,WiiSmoke.txt WiiSmoke.cs
   ```

   `WiiSmoke.txt` is any text file whose content, up to the end of the line, is `Hello from the Wii` followed by the characters U+00E9 and U+20AC (UTF-8).
2. Stage the objects in `managed/` and link it with a host, as in the build document, then make a DOL.
3. Let the host initialize the runtime as for any application, then call `wii_smoke_run` from the main thread. It prints `PASS` or `FAIL` and the reason for each test with `Console.WriteLine`. The runtime also writes what `Console.WriteLine` prints to Dolphin's OSReport UART (`SYS_Report`), where its log (Log Configuration, with "OSReport" enabled) shows it.

`Program.Main` runs the same tests, and all but `IsBigEndian` expect the byte order of the machine they run on, so the file also builds and runs as a regular .NET program on a development machine (an `EmbeddedResource` with the logical name `WiiSmoke.txt`). That checks the tests, not the port.
