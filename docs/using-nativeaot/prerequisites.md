If you're new to .NET, make sure to visit the [official starting page](http://dotnet.github.io). It will guide you through installing pre-requisites and building your first app. If you're already familiar with .NET, make sure you've [downloaded and installed the latest .NET SDK](https://www.microsoft.com/net/download/core).

The following pre-requisites need to be installed for building .NET projects with NativeAOT-LLVM:

## Emscripten SDK

Only needed when targeting `browser-wasm`. With the [MSBuild SDK](compiling.md#create-the-project), there is nothing to install: the restore gets Emscripten from nuget.org when the environment variable `EMSDK` is not set.

* These are the packages `Microsoft.NET.Runtime.Emscripten.*` that the `wasm-tools` workload of .NET uses too, in the version that we test against. The download has about 390 MB on Windows, 285 MB on Linux and 350 MB on macOS. They take 1.5 GB on disk on Windows, and NuGet keeps them in its package folder for all projects.
* On Linux, Emscripten needs `python3`, for example from `sudo apt-get install python3`. The packages for Windows and macOS bring Python.
* Only a restore for `browser-wasm` gets them. In a Blazor project, which is always for the browser, only `dotnet publish` does, so that `dotnet build` and `dotnet run` stay quick. To publish there with `--no-restore`, restore with `-p:IlcEmscriptenDownload=true` first, or else the publish stops with the error `NAOTLLVM015`.
* Blazor, `DotNetJsApi` and `WasmEnableThreads` need nothing else.
* `IlcEmscriptenDownload=false` turns the download off, for builds without network access.

A project that [references the packages itself](manual-setup.md) needs an installed Emscripten. An installed one also works with the MSBuild SDK:

* Install and activate Emscripten. See [Install Emscripten](https://emscripten.org/docs/getting_started/downloads.html#installation-instructions-using-the-emsdk-recommended).
* We strongly recommend using the same version that we test against, which is the version .NET 11 itself uses: see [emscripten-version.txt](../../src/mono/browser/emscripten-version.txt).
```
./emsdk install <version>
./emsdk activate <version>
```
* Set the environment variable `EMSDK` to its directory, which the script `emsdk_env` in it does.

## WASI SDK

* Only needed when targeting `wasi-wasm`. With the [MSBuild SDK](compiling.md#create-the-project), the restore gets [a package with it](compiling.md#choosing-the-wasi-sdk) when none is installed. Without it, the publish downloads the SDK. Install it yourself for builds without network access, for C++ code, or to use the same one elsewhere.
* Download [the WASI SDK](https://github.com/WebAssembly/wasi-sdk/releases), extract it and set the `WASI_SDK_PATH` environment variable to the directory containing `share/wasi-sysroot`.
* We strongly recommend using the same version that we test against, which is the version .NET 11 itself uses: see [wasi-sdk-version.txt](../../eng/wasm/wasi-sdk-version.txt).
* WASI SDK 35 is supported too. To have both installed, set `WASI_SDK_PATH_33` and `WASI_SDK_PATH_35` to their directories: see [`IlcWasiSdkVersion`](compiling.md#choosing-the-wasi-sdk).
