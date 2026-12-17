# Test.CoreLib

This is a minimum viable core library for test purposes.

## How to use this

Test.CoreLib gets built as part of the repo. After you build the repo:

1. Compile your test program against Test.CoreLib

```
csc /noconfig /nostdlib Program.cs /r:<repo_root>\bin\Product\Windows_NT.x64.Debug\Test.CoreLib\Test.CoreLib.dll /out:repro.exe
```

2. Compile the IL with ILC

Use ilc.dll that was built with the repo to compile the program.

```
ilc repro.exe -o:repro.obj -r:<repo_root>\bin\Product\Windows_NT.x64.Debug\Test.CoreLib\Test.CoreLib.dll --systemmodule Test.CoreLib
```

3. Use native linker to link

## The LLVM flavor

Build Test.CoreLib with `/p:NativeAotLlvm=true` (after building the LLVM runtime flavor with the same property, see `docs/workflow/building/coreclr/nativeaot-llvm.md`) to get the library for the LLVM code generation of native targets. It goes to a `llvm` folder next to the default one and shares none of its intermediate files:

```
dotnet build src/coreclr/nativeaot/Test.CoreLib/src/Test.CoreLib.csproj -c Release -p:TargetArchitecture=x64 -p:NativeAotLlvm=true
```

Compile the program against that Test.CoreLib and give ILC the LLVM options, plus `--generateunmanagedentrypoints:Test.CoreLib` for the exports the runtime calls:

```
ilc repro.exe -o:repro.obj -r:Test.CoreLib.dll --systemmodule:Test.CoreLib --generateunmanagedentrypoints:Test.CoreLib --targetarch:x64 --targetos:windows --codegen:llvm
```

ILC writes bitcode modules (`repro.*.bc`). Compile them with clang and link the objects with `bootstrapper.Llvm.obj`, `Runtime.Llvm.lib` and the other libraries of `artifacts/bin/coreclr/<os>.<arch>.<config>/aotsdk`, as `Microsoft.NETCore.Native.targets` does for a regular application.
