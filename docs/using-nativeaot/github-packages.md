# Using the NativeAOT-LLVM packages from GitHub Packages

Releases are on [nuget.org](https://www.nuget.org/packages/GerardSmit.NativeAOT.LLVM), which needs no setup: see [Compiling with NativeAOT-LLVM](compiling.md). This page is about nightly builds. The [NativeAOT-LLVM workflow](../../.github/workflows/nativeaot-llvm.yml) of this repository builds the packages on every push to `feature/NativeAOT-LLVM` and publishes them to the GitHub Packages NuGet feed of the repository owner:

```
https://nuget.pkg.github.com/GerardSmit/index.json
```

The following packages are published, all with the same version, except those of the WASI SDK and clang. Each one except these and the SDKs is there a second time, under [the name it had first](manual-setup.md).

| Package | Contents |
| --- | --- |
| `GerardSmit.NativeAOT.LLVM`, `.Web`, `.BlazorWebAssembly` | The [MSBuild SDKs](compiling.md#create-the-project), which reference the others |
| `GerardSmit.NativeAOT.LLVM.Build` | Build integration (MSBuild targets) |
| `GerardSmit.NativeAOT.LLVM.Runtime.win-x64`, `.linux-x64`, `.linux-arm64`, `.osx-arm64` | The compiler (ILC and the LLVM RyuJit) for the machine that compiles, and the runtime for [native apps](native-targets.md) |
| `GerardSmit.NativeAOT.LLVM.Runtime.browser-wasm`, `.wasi-wasm` | The runtime and framework libraries for WebAssembly |
| `GerardSmit.NativeAOT.LLVM.Runtime.multithread.browser-wasm`, `.multithread.wasi-wasm` | The same for [threaded apps](#managed-threads-on-webassembly) |
| `GerardSmit.NativeAOT.LLVM.Runtime.multithread-p3.wasi-wasm` | The same for [cooperative threads on WASI preview 3](wasi-threads.md#cooperative-threads-on-preview-3) |
| `GerardSmit.NativeAOT.LLVM.Runtime.win-x86` | The runtime for `win-x86`, only in releases |
| `GerardSmit.NativeAOT.LLVM.Runtime.nds`, `.3ds`, `.gamecube`, `.wii`, `.wiiu`, `.psp`, `.vita`, `.wince` | The runtime for [consoles](consoles.md), only in releases |
| `GerardSmit.NativeAOT.LLVM.WasiSdk.33.<host>`, `.WasiSdk.35.<host>` | The part of the [WASI SDK](compiling.md#choosing-the-wasi-sdk) that a publish for `wasi-wasm` uses. They have the version of the WASI SDK |
| `GerardSmit.NativeAOT.LLVM.Clang.22.<host>` | The [clang](native-targets.md#clang) that compiles native apps. They have the version of LLVM |
| `GerardSmit.NativeAOT.LLVM.AspNetCore` | Optional [ASP.NET Core servers](aspnetcore-server.md) for WebAssembly hosts |
| `GerardSmit.NativeAOT.LLVM.Wasi` | Optional [WASI host services](compiling.md#wasi-host-services) |

The [ARM64 workflow](../../.github/workflows/nativeaot-llvm-arm64.yml) builds Linux ARM64 and Apple silicon compilers on hosted runners using the same commit, version and build ID. Each platform runs browser and WASI tests on the same runner that built its compiler. Each passing host publishes independently to GitHub Packages and, for a tag, to nuget.org and the release. They can appear a few hours after the x64 packages; until then, a restore on an ARM64 machine fails. To backfill a release, run the ARM64 workflow with the original push run ID and enable publication. To retest previously built binaries, also set `host-run-id` to an ARM64 workflow run with both host artifacts for that version and commit.

## Releases and nightly builds

| | Nightly build | Release |
| --- | --- | --- |
| Built from | every push to `feature/NativeAOT-LLVM` | a tag `v11.0.<patch>-llvm.<number>` |
| Version | `11.0.<patch>-servicing.<date>.<run>` | `11.0.<patch>-llvm.<number>` |
| Published to | GitHub Packages | nuget.org, GitHub Packages and the GitHub release of the tag |

The GitHub release lists the pull requests and issues since the previous one, and has the packages attached, so they can be downloaded without a token. To use downloaded packages, put them in a directory and add it as a NuGet source:

```bash
dotnet nuget add source /path/to/packages --name nativeaot-llvm
```

In a project that [references the packages itself](manual-setup.md), a floating version such as `11.0.*-*` picks a nightly build over a release, because `servicing` sorts after `llvm`. To stay on a release, reference its exact version.

To make a release, push a tag to the commit to release. Its version has to match the one in `eng/Versions.props`:

```bash
git tag v11.0.1-llvm.1 <commit>
git push origin v11.0.1-llvm.1
```

The workflow publishes to nuget.org with [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): nuget.org gives it a key for one hour, so the repository has no secret. The owner of the packages has a policy for each workflow file that publishes, `nativeaot-llvm.yml` and `nativeaot-llvm-arm64.yml`. The repository variable `NUGET_ORG_PUBLISH` turns this step on (`true`). When it fails, run the failed job again: packages that nuget.org already has are skipped.

## Tool versions

The packages are built and tested with the same WebAssembly tool versions as .NET 11 itself, so that one installation serves both:

| Tool | Version | Source of truth |
| --- | --- | --- |
| Emscripten | 6.0.2 | `src/mono/browser/emscripten-version.txt` |
| WASI SDK | 33.0 | `eng/wasm/wasi-sdk-version.txt` |
| WASI SDK, [optional second version](compiling.md#choosing-the-wasi-sdk) | 35.0 | `eng/pipelines/runtimelab/wasi-sdk-p3-version.txt` |
| wasmtime (for running/testing) | 45.0.0 | `src/mono/wasi/wasmtime-version.txt` |
| wasmtime (for running/testing cooperative threads) | 52.0.1 | `eng/pipelines/runtimelab/wasmtime-p3-threads-version.txt` |
| wasmtime (for running/testing threaded WASI) | see [threads on WASI](wasi-threads.md) | `eng/pipelines/runtimelab/wasmtime-threads-version.txt` |

With the MSBuild SDK, both come by themselves. To install them, for `browser-wasm`, point the `EMSDK` environment variable at an [emsdk](https://github.com/emscripten-core/emsdk) checkout with that version installed and activated (`./emsdk install 6.0.2 && ./emsdk activate 6.0.2`). For `wasi-wasm`, set `WASI_SDK_PATH` to an extracted [WASI SDK](https://github.com/WebAssembly/wasi-sdk/releases). See [prerequisites](prerequisites.md).

## Authenticating

GitHub Packages requires authentication even for packages of public repositories. Create a [personal access token (classic)](https://github.com/settings/tokens) with the `read:packages` scope and make it available to NuGet without committing it, e.g. through an environment variable:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="nativeaot-llvm" value="https://nuget.pkg.github.com/GerardSmit/index.json" />
  </packageSources>
  <packageSourceCredentials>
    <nativeaot-llvm>
      <add key="Username" value="GITHUB_USERNAME" />
      <add key="ClearTextPassword" value="%NATIVEAOT_LLVM_PACKAGES_TOKEN%" />
    </nativeaot-llvm>
  </packageSourceCredentials>
  <packageSourceMapping>
    <packageSource key="nativeaot-llvm">
      <package pattern="GerardSmit.NativeAOT.LLVM*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

Alternatively, register the source once per machine (the token ends up in the user-level NuGet configuration):

```bash
dotnet nuget add source "https://nuget.pkg.github.com/GerardSmit/index.json" --name nativeaot-llvm --username GITHUB_USERNAME --password <token> --store-password-in-clear-text
```

In a GitHub Actions workflow of another repository, the workflow's own `GITHUB_TOKEN` can be used instead of a personal token once that repository has been granted read access to the packages (package settings, "Manage Actions access"); the job needs `permissions: packages: read`.

The MSBuild SDK comes from the feed too, so the source has to be in a `nuget.config` or in the configuration of the user: a property of the project is too late for it.

## Using a nightly build

Name the exact version of the build in the project. An SDK can't have a floating version:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/11.0.1-servicing.26630.5">
```

## Managed threads on WebAssembly

For a threaded build, set this property and publish with `-r browser-wasm` or `-r wasi-wasm`:

```xml
<PropertyGroup>
  <WasmEnableThreads>true</WasmEnableThreads>
</PropertyGroup>
```

The MSBuild SDK then brings the threaded runtime. A project that
[references the packages itself](manual-setup.md) also needs this one, in the version of the
others:

```xml
<ItemGroup>
  <PackageReference Include="GerardSmit.NativeAOT.LLVM.Runtime.multithread.$(RuntimeIdentifier)"
                    Version="$(IlcLlvmPackageVersion)" />
</ItemGroup>
```

The RID stays unchanged. The build looks up the threaded runtime under
`runtimes/multithread.<rid>`. Omitting the property and reference keeps the
single-threaded runtime. Browser builds require shared memory and web workers,
typically with COOP and COEP response headers. WASI builds use the preview 1
threads sysroot and require a host implementing `wasi.thread-spawn`. With
`WasiVersion=p3`, they use cooperative threads and the package
`GerardSmit.NativeAOT.LLVM.Runtime.multithread-p3.wasi-wasm` instead. See
[threads on WASI](wasi-threads.md).
