# Using the NativeAOT-LLVM packages from GitHub Packages

The [NativeAOT-LLVM workflow](../../.github/workflows/nativeaot-llvm.yml) of this repository builds the compiler and runtime packages on every push to `feature/NativeAOT-LLVM` and publishes them to the GitHub Packages NuGet feed of the repository owner:

```
https://nuget.pkg.github.com/<owner>/index.json
```

The following packages are published, all with the same version:

| Package | Contents |
| --- | --- |
| `Microsoft.DotNet.ILCompiler.LLVM` | Build integration (MSBuild targets) |
| `Microsoft.DotNet.ILCompiler.LLVM.AspNetCore` | Optional [ASP.NET Core servers](aspnetcore-server.md) for WebAssembly hosts |
| `runtime.win-x64.Microsoft.DotNet.ILCompiler.LLVM` | The compiler (ILC and the LLVM RyuJit) for Windows x64 build machines |
| `runtime.linux-x64.Microsoft.DotNet.ILCompiler.LLVM` | The compiler for Linux x64 build machines |
| `runtime.linux-arm64.Microsoft.DotNet.ILCompiler.LLVM` | The compiler for Linux arm64 build machines |
| `runtime.osx-arm64.Microsoft.DotNet.ILCompiler.LLVM` | The compiler for macOS arm64 (Apple silicon) build machines |
| `runtime.browser-wasm.Microsoft.DotNet.ILCompiler.LLVM` | The runtime and framework libraries for `browser-wasm` |
| `runtime.wasi-wasm.Microsoft.DotNet.ILCompiler.LLVM` | The runtime and framework libraries for `wasi-wasm` |
| `Microsoft.DotNet.ILCompiler.LLVM.Wasi` | Optional: [WASI host services](compiling.md#wasi-host-services) for applications |

The [ARM64 workflow](../../.github/workflows/nativeaot-llvm-arm64.yml) builds Linux ARM64 and Apple silicon compilers on hosted runners using the same commit, version and build ID. Each platform runs browser and WASI tests on the same runner that built its compiler. Each passing host publishes independently to GitHub Packages and the corresponding tagged release. They can appear after the x64 packages. To backfill a release, run the ARM64 workflow with the original push run ID and enable publication. To retest previously built binaries, also set `host-run-id` to an ARM64 workflow run with both host artifacts for that version and commit.

## Releases and nightly builds

| | Nightly build | Release |
| --- | --- | --- |
| Built from | every push to `feature/NativeAOT-LLVM` | a tag `v11.0.<patch>-llvm.<number>` |
| Version | `11.0.<patch>-servicing.<date>.<run>` | `11.0.<patch>-llvm.<number>` |
| Published to | GitHub Packages | GitHub Packages and the GitHub release of the tag |

A release lists the pull requests and issues since the previous one, and has the packages attached, so they can be downloaded without a token. To use downloaded packages, put them in a directory and add it as a NuGet source:

```bash
dotnet nuget add source /path/to/packages --name nativeaot-llvm
```

A floating version such as `11.0.*-*` picks a nightly build over a release, because `servicing` sorts after `llvm`. To stay on a release, reference its exact version.

To make a release, push a tag to the commit to release. Its version has to match the one in `eng/Versions.props`:

```bash
git tag v11.0.1-llvm.1 <commit>
git push origin v11.0.1-llvm.1
```

## Tool versions

The packages are built and tested with the same WebAssembly tool versions as .NET 11 itself, so that one installation serves both:

| Tool | Version | Source of truth |
| --- | --- | --- |
| Emscripten | 6.0.2 | `src/mono/browser/emscripten-version.txt` |
| WASI SDK | 33.0 | `eng/wasm/wasi-sdk-version.txt` |
| WASI SDK, [optional second version](compiling.md#choosing-the-wasi-sdk) | 35.0 | `eng/pipelines/runtimelab/wasi-sdk-p3-version.txt` |
| wasmtime (for running/testing) | 45.0.0 | `src/mono/wasi/wasmtime-version.txt` |
| wasmtime (for running/testing threaded WASI) | see [threads on WASI](wasi-threads.md) | `eng/pipelines/runtimelab/wasmtime-threads-version.txt` |

For `browser-wasm`, point the `EMSDK` environment variable at an [emsdk](https://github.com/emscripten-core/emsdk) checkout with that version installed and activated (`./emsdk install 6.0.2 && ./emsdk activate 6.0.2`). For `wasi-wasm`, set `WASI_SDK_PATH` to an extracted [WASI SDK](https://github.com/WebAssembly/wasi-sdk/releases). See [prerequisites](prerequisites.md).

## Authenticating

GitHub Packages requires authentication even for packages of public repositories. Create a [personal access token (classic)](https://github.com/settings/tokens) with the `read:packages` scope and make it available to NuGet without committing it, e.g. through an environment variable:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="nativeaot-llvm" value="https://nuget.pkg.github.com/OWNER/index.json" />
  </packageSources>
  <packageSourceCredentials>
    <nativeaot-llvm>
      <add key="Username" value="GITHUB_USERNAME" />
      <add key="ClearTextPassword" value="%NATIVEAOT_LLVM_PACKAGES_TOKEN%" />
    </nativeaot-llvm>
  </packageSourceCredentials>
  <packageSourceMapping>
    <packageSource key="nativeaot-llvm">
      <package pattern="Microsoft.DotNet.ILCompiler.LLVM" />
      <package pattern="Microsoft.DotNet.ILCompiler.LLVM.Wasi" />
      <package pattern="runtime.*.Microsoft.DotNet.ILCompiler.LLVM" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

Alternatively, register the source once per machine (the token ends up in the user-level NuGet configuration):

```bash
dotnet nuget add source "https://nuget.pkg.github.com/OWNER/index.json" --name nativeaot-llvm --username GITHUB_USERNAME --password <token> --store-password-in-clear-text
```

In a GitHub Actions workflow of another repository, the workflow's own `GITHUB_TOKEN` can be used instead of a personal token once that repository has been granted read access to the packages (package settings, "Manage Actions access"); the job needs `permissions: packages: read`.

The feed can also be passed to a build without a `nuget.config`, e.g. `dotnet publish -p:RestoreAdditionalProjectSources=https://nuget.pkg.github.com/OWNER/index.json`; the credentials still have to be configured for that source.

## Referencing the packages

```xml
<PropertyGroup>
  <TargetFramework>net11.0</TargetFramework>
  <PublishTrimmed>true</PublishTrimmed>
  <SelfContained>true</SelfContained>
  <MSBuildEnableWorkloadResolver>false</MSBuildEnableWorkloadResolver>
</PropertyGroup>

<ItemGroup>
  <PackageReference Include="Microsoft.DotNet.ILCompiler.LLVM" Version="11.0.*-*" />
  <PackageReference Include="runtime.$(NETCoreSdkPortableRuntimeIdentifier).Microsoft.DotNet.ILCompiler.LLVM" Version="11.0.*-*" />
</ItemGroup>
```

Both references must resolve to _the same version_; pin an exact version (for example in `Directory.Packages.props`) for reproducible builds. Then publish as described in [Compiling with NativeAOT-LLVM](compiling.md):

```bash
dotnet publish -r browser-wasm -c Release
dotnet publish -r wasi-wasm -c Release
```

## Managed threads on WebAssembly

For a threaded build, add this property and target reference to the application, keeping
the normal compiler and host references. Set `IlcLlvmPackageVersion` to the same published
version for all three references. Publish with `-r browser-wasm` or `-r wasi-wasm`.

```xml
<PropertyGroup>
  <WasmEnableThreads>true</WasmEnableThreads>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="runtime.multithread.$(RuntimeIdentifier).Microsoft.DotNet.ILCompiler.LLVM"
                    Version="$(IlcLlvmPackageVersion)" />
</ItemGroup>
```

The RID stays unchanged. The build looks up the threaded runtime under
`runtimes/multithread.<rid>`. Omitting the property and reference keeps the
single-threaded runtime. Browser builds require shared memory and web workers,
typically with COOP and COEP response headers. WASI builds use the preview 1
threads sysroot and require a host implementing `wasi.thread-spawn`, see
[threads on WASI](wasi-threads.md).
