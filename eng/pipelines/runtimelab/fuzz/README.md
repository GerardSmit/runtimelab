# Differential fuzzing of native LLVM code generation

`fuzz.py` generates random C# programs with the [Fuzzlyn](https://github.com/jakobbotsch/Fuzzlyn)
generator (MIT license), compiles each batch once per variant and compares a checksum of every value
the programs compute. NativeAOT with RyuJIT is the reference; the LLVM variants are NativeAOT-LLVM
in Release, Debug, `OptimizationPreference=Size` and with emulated exception handling. A CoreCLR
variant tells whether NativeAOT itself agrees with the JIT. The full description is in the header of
`fuzz.py`.

## Setup

Fuzzlyn is a development tool and is not part of the repository. Build the commit the CI job uses:

```
git clone https://github.com/jakobbotsch/Fuzzlyn <dir>
git -C <dir> checkout f3fe424e2b22cedee07b7b0088f6991ce16b96f3
./dotnet.cmd build <dir>/Fuzzlyn/Fuzzlyn.csproj -c Release -o <dir>/bin
```

The LLVM variants use the packages of this repository's build, like a user's project does:

```
./build.cmd clr.llvmjit+clr.aot -a x64 -c Release
./build.cmd nativeaot.packages -a x64 -c Release
# for each target architecture (x64, x86):
./build.cmd libs -a x86 -c Release
./build.cmd clr.nativeaotruntime+clr.nativeaotlibs+nativeaot.build -a x86 -c Release /p:NativeAotLlvm=true
./build.cmd nativeaot.packages -a x86 -c Release /p:NativeAotLlvm=true
```

## Running

```
python eng/pipelines/runtimelab/fuzz/fuzz.py --fuzzlyn <dir>/bin/Fuzzlyn.exe --batches 50 --batch-size 50 --jobs 4
python eng/pipelines/runtimelab/fuzz/fuzz.py --fuzzlyn <dir>/bin/Fuzzlyn.exe --rid win-x86 --work artifacts/fuzz-x86 ...
```

- A run prints its seed sequence; `--seed` repeats it and `--seeds` reruns single programs.
- `--rotate` builds the reference and the first LLVM variant for every batch and the other variants in
  turns, one per batch, which covers more programs in the same time.
- Mismatching batches are kept under `<work>/mismatches/<batch>` with the sources and the output of
  every variant. Rerun the program with `--seeds <seed> --sites` to see the first value that differs.
- `<work>/summary.jsonl` has one line per batch, to total a long campaign.
- A Debug variant that differs from the Release reference is checked against NativeAOT in Debug
  (`ryujit-debug`, built only then): the C# compiler emits different IL for some code in Debug, so such a
  program can compute other values in Debug with any compiler.
- NativeAOT throws `PlatformNotSupportedException` from `RuntimeHelpers.InitializeArray` when the JIT
  doesn't expand the call, which depends on the IL and on the JIT (RyuJIT on x86 misses some that the LLVM
  JIT expands). Where the reference throws it and a variant runs on, the variant only has to agree with the
  reference on every checksum site before the exception; the harness reruns that program with `--sites`
  to check.
- `--llvm-props=-p:IlcToolsPath=<repo>/artifacts/bin/coreclr/windows.x64.Release/ilc-published/`
  tests the compiler of a checkout without packing it.

Each real miscompile gets its own issue with a reduced repro, and a regression test in
`src/tests/nativeaot/SmokeTests/LlvmCodegen`.
