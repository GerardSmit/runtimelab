# Setting up a project by hand

The [MSBuild SDK](compiling.md#create-the-project) does all of this. A project that can't use it, because it needs another SDK, references the packages itself. All packages of a project need the same version.

| Package on nuget.org | On [GitHub Packages](github-packages.md) also as | Contents |
| --- | --- | --- |
| `GerardSmit.NativeAOT.LLVM.Build` | `Microsoft.DotNet.ILCompiler.LLVM` | Build integration (MSBuild targets) |
| `GerardSmit.NativeAOT.LLVM.Runtime.<rid>` | `runtime.<rid>.Microsoft.DotNet.ILCompiler.LLVM` | The runtime for a target, and the compiler for a machine that compiles |
| `GerardSmit.NativeAOT.LLVM.AspNetCore` | `Microsoft.DotNet.ILCompiler.LLVM.AspNetCore` | [ASP.NET Core servers](aspnetcore-server.md) for WebAssembly hosts |
| `GerardSmit.NativeAOT.LLVM.Wasi` | `Microsoft.DotNet.ILCompiler.LLVM.Wasi` | [WASI host services](compiling.md#wasi-host-services) |

The packages with the two names have the same files. Use the names of one column in a project, not both.

## References

```xml
<PropertyGroup>
  <IlcLlvmPackageVersion>11.0.1-llvm.6</IlcLlvmPackageVersion>
</PropertyGroup>

<ItemGroup>
  <PackageReference Include="GerardSmit.NativeAOT.LLVM.Build" Version="$(IlcLlvmPackageVersion)" />
  <PackageReference Include="GerardSmit.NativeAOT.LLVM.Runtime.$(NETCoreSdkPortableRuntimeIdentifier)" Version="$(IlcLlvmPackageVersion)" />
</ItemGroup>
```

The first package brings the runtime of the target. The second one has the compiler for the machine that compiles.

## Properties

Set up the project as follows for WebAssembly. `PublishAot` needs the extra `KnownILCompilerPack` item: the SDK has no compiler for the WebAssembly runtime identifiers and otherwise stops with `NETSDK1203: Ahead-of-time compilation is not supported for the target runtime identifier 'browser-wasm'`, before it restores any package. The item tells it to use the packages from the previous step instead:
```xml
<PropertyGroup>
  <PublishAot>true</PublishAot>
  <NativeCodeGen>llvm</NativeCodeGen>
  <MSBuildEnableWorkloadResolver>false</MSBuildEnableWorkloadResolver>
</PropertyGroup>

<ItemGroup>
  <KnownILCompilerPack Remove="Microsoft.DotNet.ILCompiler" />
  <KnownILCompilerPack Include="GerardSmit.NativeAOT.LLVM.Build"
                       TargetFramework="net11.0"
                       ILCompilerPackNamePattern="GerardSmit.NativeAOT.LLVM.Runtime.**RID**"
                       ILCompilerRuntimePackNamePattern="GerardSmit.NativeAOT.LLVM.Runtime.**RID**"
                       ILCompilerPackVersion="$(IlcLlvmPackageVersion)"
                       ILCompilerPortableRuntimeIdentifiers="win-x64;win-arm64;linux-x64;linux-arm64;osx-x64;osx-arm64;browser-wasm;wasi-wasm"
                       ILCompilerRuntimeIdentifiers="win-x64;win-arm64;linux-x64;linux-arm64;osx-x64;osx-arm64;browser-wasm;wasi-wasm" />
</ItemGroup>
```
The runtime identifiers of the machine that compiles (`win-x64`, `linux-arm64`, and so on) must be in both lists. The [smoke test project](../../eng/pipelines/runtimelab/smoke-test-publishaot/PublishAotSmokeTest.csproj) does the same with the other package names.

Without `PublishAot`, the packages compile the application when it is published for a WebAssembly runtime identifier. In that case leave the item out and add
```xml
<PropertyGroup>
  <PublishTrimmed>true</PublishTrimmed>
  <SelfContained>true</SelfContained>
  <MSBuildEnableWorkloadResolver>false</MSBuildEnableWorkloadResolver>
</PropertyGroup>
```

The wasm-tools workload is identified as a dependency even though it is not used, hence `MSBuildEnableWorkloadResolver=false`.

For native targets such as `win-x64`, `PublishAot` together with `<NativeCodeGen>llvm</NativeCodeGen>` selects the LLVM compiler, and the `KnownILCompilerPack` item is not needed. See [Compiling native apps with LLVM](native-targets.md) for the supported runtime identifiers and what to install.

A threaded WebAssembly app (`WasmEnableThreads`) also needs a reference to the threaded runtime, see [Managed threads on WebAssembly](github-packages.md#managed-threads-on-webassembly).
