# Building the experimental native LLVM backend

The native backend uses ILC to generate LLVM bitcode, clang to compile it and the platform linker to produce an executable or library. ILC derives the triple and data layout from the target architecture and OS. Build the compiler, LLVM JIT and runtime libraries together. They share private interfaces, frame layouts and GC maps.

## Windows x64

Install the [Windows build prerequisites](../../requirements/windows-requirements.md) and clang 22. Make sure clang is on your path or installed in `%ProgramFiles%\LLVM\bin`. Run the following in PowerShell 7 from the repository root.

```powershell
./eng/pipelines/runtimelab/install-llvm.ps1 -Configs Release
./build.cmd libs -a x64 -c Release
./build.cmd clr.llvmjit+clr.aot -a x64 -c Release /p:NativeAotLlvm=true
./build.cmd nativeaot.packages -a x64 -c Release /p:NativeAotLlvm=true
./eng/pipelines/runtimelab/test-packages.ps1 -TargetOS win
./eng/pipelines/runtimelab/test-native.ps1
```

The LLVM build must include LLVMCore, LLVMBitWriter and LLVMAsmParser. If you already built these libraries, set `LLVM_CMAKE_CONFIG_RELEASE` to the directory containing LLVMConfig.cmake and omit the first command. If the default toolset of Visual Studio is newer than MSVC 14.50, the script builds LLVM with the v143 toolset, which is a separate component of the Visual Studio installer.

The package test creates an isolated project and package cache. It uses the two locally built packages in `artifacts/packages/Release/Shipping`. The win-x64 package contains both the compiler and the target runtime. Set `PublishAot` to `true` and `NativeCodeGen` to `llvm` in a project referencing those packages, as in the [smoke test](../../../../eng/pipelines/runtimelab/smoke-test/SmokeTest.csproj). Publish with `dotnet publish -c Release -r win-x64`. Look for a `*.data.bc` file alongside the method bitcode under `obj` to confirm that the SDK used the LLVM compiler.

The native test script builds the P/Invoke and shared library dependencies, then compiles and runs the smoke tests with the published compiler. It also reruns the exception, shared library, diagnostics and GC polling tests with emulated exception handling.

## Native project settings

| MSBuild property | Behavior |
| --- | --- |
| `IlcLlvmExceptionHandlingModel` | By default, Windows x64 uses SEH, and Linux x64 and macOS ARM64 use the system unwinder. Choose `emulated` for the thread-local exception flag. Other native targets default to `emulated`. |
| `IlcLlvmMethodLevelVirtualUnwindModel` | Native targets default to `precise`, including builds with stack traces disabled. The legacy value `native` selects sparse frames and conservative scanning. This setting is independent of the exception transport. |
| `IlcMaxLlvmModuleCount` | Limits compilation units. ILC partitions method and data bitcode separately. Ordered sections and image-relative references stay together. |
| `NativeDebugSymbols` | Enables CodeView on Windows or DWARF on Unix. The platform linker produces the final debug artifacts. |
| `IlcDehydrate` | Compresses initialization data with the same default as regular NativeAOT: on by default, but on Windows only when set to `true` or with `OptimizationPreference=Size`. Set to `false` to turn it off. Applies to x64 and Arm64 targets with relative pointers. Mach-O x64 requires absolute pointers for cross-module references, so it is never dehydrated. |
| `NativeLib` | Use `Shared` for a library with unmanaged exports or `Static` for an archive of the generated objects and library bootstrapper. Both export the `UnmanagedCallersOnly` methods that have an entry point (`IlcExportUnmanagedEntrypoints` defaults to `true` for them; an executable has to ask for it). The runtime starts on the first call of an export. |
| `WasmImportLinkage` | Only selects a host import on WebAssembly. A P/Invoke that has it is an ordinary P/Invoke on native targets. |

For static linking, retain the archive's module registration data with `/WHOLEARCHIVE` on Windows or `--whole-archive` with an ELF linker. Link the matching runtime, exception, GC and platform libraries from the SDK. The archive alone does not include them. The [StaticLibrary smoke test](../../../../src/tests/nativeaot/SmokeTests/StaticLibrary/StaticLibrary.csproj) links the archive into a C host this way on Windows and calls its exports.

## Debugging WebAssembly

`NativeDebugSymbols` makes the LLVM backend emit DWARF, which LLDB (with `wasmtime -g`) and Chromium's DWARF extension read. It describes methods, parameters, locals, types, static fields, inlined code (each inlinee gets its own subprogram, line table and variables, one document per sequence point) and funclets (outlined as `<method>$<kind>`). Each call has the line of its own IL offset, except an inlined one, which has the line of its statement: the inliner does not reliably know the offset of its call. The module without the DWARF is the same as without `NativeDebugSymbols`, so Release builds do not grow unless the property is set. The stack trace line numbers do not depend on it.

`src/tests/nativeaot/SmokeTests/HelloWasm/WasmDebugging.cs` and `WasmDebugging.py` check this with LLDB, in unoptimized code (`WasmDebugging.csproj`) and in optimized code (`WasmDebugging.Optimized.csproj`). The tests connect to the debugger stub of `wasmtime run -g` (`WASM_DEBUGGING_GDB_REMOTE`), where the types of the debug information are complete, and use one-shot breakpoints. The stepping test launches `wasmtime` under LLDB instead (`WASM_DEBUGGING_ONLY=stepping`), which does not work on Windows. The `debug-tests-linux` job of the CI workflow runs both, and `WasmDebuggingTestLauncher.sh` is the script to run them with on a Linux host: build the projects with `BuildWasmDebuggingTests=true` and have `lldb` (with Python) and `wasmtime` on the path.

In a browser, `NativeDebugSymbols` makes Emscripten write the DWARF to `<name>.debug.wasm` next to the module, which names it in its `external_debug_info` section; `llvm-dwarfdump --verify` accepts the file. A Chromium-based browser that loads such a module reports it through the DevTools protocol with `debugSymbols` of type `ExternalDWARF` and that file name, which is what the DWARF extension of Chrome DevTools reads (checked with a headless browser and the unoptimized `WasmDebugging` build for the browser target). Stepping through the code with the extension has not been tried: it is installed from the Chrome Web Store into a browser profile, and driven through the DevTools user interface, which a test cannot do.

Known limits:

- A parameter of an inlined method is described when the inliner gave it a temporary or replaced it with a constant. When the argument is a local of the caller that the inlinee reads as it is, the variable to look at is the caller's.
- A funclet sees the shadow frame only: the locals of its method that live in registers are listed in it as optimized out. Optimized code also removes the locals and parameters whose values it folds.
- The sequence points of C# are at the start of its statements, so the line of a call is that of its statement; compilers with sequence points inside expressions get the line of each call.
- The tests need LLDB with Python, which the WASI SDK does not include, so they run on Linux (and in WSL) only. In the browser, the DWARF extension of Chrome DevTools has not been tried with the debug information.

## Runtime and platform coverage

The runtime uses cooperative GC suspension, a guarded shadow stack per thread and a finalizer thread. The compiler spills live references before GC safe points. Precise frames describe reference slots, and the runtime pins reported roots while native aliases may exist. On Windows and Linux x64, eligible null and integer division checks use marked fault sites. Other operations retain explicit checks. Pass `--codegenopt:JitLlvmImplicitChecks=0` to ILC to diagnose a fault using explicit checks.

The native ABI classifier covers x86, Windows and System V x64, Arm and Arm64. P/Invokes can use the platform loader or direct linking. Native delegate thunks grow on demand. The platform-specific SIMD implementations cover selected `Vector128`, x86 and Arm operations. Check `IsSupported` before using a platform intrinsic. `WasmEnableSIMD` applies only to WebAssembly, where it defaults to `true` for browser and WASI. Set it to `false` for a smaller module.

The Windows x64 workflow exercises packages and smoke tests. Cross-compiling an object checks its ABI and relocations, but running an application also requires a matching SDK, runtime and hardware. Treat other platforms as experimental.
