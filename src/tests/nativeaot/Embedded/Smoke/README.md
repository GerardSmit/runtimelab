# Embedded smoke tests

Managed tests of the parts of the runtime where the embedded platforms differ from other systems: threads that return while the GC runs, timed `Monitor.Wait` calls and the process-wide memory barrier. They are plain C# files without a project, so that they build with the SDK of any embedded platform (see [Horizon](../../../../../docs/workflow/building/coreclr/nativeaot-llvm-horizon.md) and [PS Vita](../../../../../docs/workflow/building/coreclr/nativeaot-llvm-vita.md)).

| File | What it checks |
| --- | --- |
| `Motion.cs` | Compiler-only checks for hot loops, GC polls and ordinary managed volatile reads. |
| `ObjectHeaders.cs` | Identity hashes, recursive monitors and payloads across a compacting GC. |
| `Simd.cs` | Float lane ordering, integer wraparound, and fallback arithmetic on `Vector128<T>` and `Vector<T>`. |
| `Threads.cs` | Threads start, allocate and return, while the main thread collects the GC heap. A thread that returns must be detached, or the next GC reads a thread that is gone. |
| `Waits.cs` | `Monitor.Wait(obj, 100)` returns after about 100 ms, and a pulse ends a longer wait early. A wrong clock for the condition makes a timed wait return at once or never. |
| `Barrier.cs` | Stress test of the memory barrier. Two threads publish freshly initialized objects with plain stores, two threads read them back, and the main thread calls `GC.Collect` in a loop for 10 seconds. A reader fails if an object is not fully initialized, or if a slot goes back in time. It only means something on an embedded platform with several cores (the PS Vita). |

## Check compiler output

Build the files as `Smoke.dll`. Set `ILC` to the path of the matching `ilc` executable or `ilc.dll`. Put the LLVM tools on PATH and pass the same assembly references as the application build. For example, with the Wii U references in `references.rsp`, run

```bash
bash eng/embedded/test-codegen.sh wiiu Smoke.dll @references.rsp
```

The test compiles `Simd.Check` in both output modes, checks the ELF format and verifies the SIMD instructions or helper symbols. It also compiles `Motion.Advance` and `Motion.ReadPublished` to native objects. The loop must retain both the trap check and the slow call without an acquire barrier on the probe. The managed volatile read must retain its target-specific acquire sequence. DS checks ARM calls in the hot method with Thumb enabled. 3DS checks calls in both directions between ARM and Thumb code for the Minimal profile. These tests need no device.

## Run

These tests cannot run in CI: they need a console or an emulator (Vita3K for the PS Vita). CI only builds the runtime.

1. Compile the files into a native library with ILC and the SDK of the embedded platform, with the arguments of the embedded platform's document. Reference the assemblies in the SDK's `llvm/` and `framework/` directories, and turn on invariant globalization. `Program.Run` is exported as `embedded_smoke_run`, through `--export-unmanaged-entrypoints`.
2. Stage the objects in the `managed/` directory and link it with the host as the document describes.
3. Let the host initialize the runtime, as for any application, then call `embedded_smoke_run` from a thread that meets the requirements of the embedded platform (for the PS Vita, a priority number above 64). It returns the number of tests that failed, so 0 means success. Each test prints `PASS` or `FAIL` and the reason through `Console.WriteLine`, which reaches the log only where the host connects the standard streams (on the PS Vita, Vita3K shows them at the trace level).

`Program.Main` runs the same tests, so that the files also build and run as a regular .NET program on a development machine. That checks the tests, not the runtime of an embedded platform.
