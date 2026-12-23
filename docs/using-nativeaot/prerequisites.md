If you're new to .NET, make sure to visit the [official starting page](http://dotnet.github.io). It will guide you through installing pre-requisites and building your first app. If you're already familiar with .NET, make sure you've [downloaded and installed the latest .NET SDK](https://www.microsoft.com/net/download/core).

The following pre-requisites need to be installed for building .NET projects with NativeAOT-LLVM:

## Emscripten SDK

* Install and activate Emscripten. See [Install Emscripten](https://emscripten.org/docs/getting_started/downloads.html#installation-instructions-using-the-emsdk-recommended).
* We strongly recommend using the same version that we test against, which is the version .NET 11 itself uses: see [emscripten-version.txt](../../src/mono/browser/emscripten-version.txt).
```
./emsdk install <version>
./emsdk activate <version>
```

## WASI SDK

* Only needed when targeting `wasi-wasm`. The publish [downloads the SDK](compiling.md#choosing-the-wasi-sdk) when none is installed; install it yourself for builds without network access, or to use the same one elsewhere.
* Download [the WASI SDK](https://github.com/WebAssembly/wasi-sdk/releases), extract it and set the `WASI_SDK_PATH` environment variable to the directory containing `share/wasi-sysroot`.
* We strongly recommend using the same version that we test against, which is the version .NET 11 itself uses: see [wasi-sdk-version.txt](../../eng/wasm/wasi-sdk-version.txt).
* WASI SDK 35 is supported too. To have both installed, set `WASI_SDK_PATH_33` and `WASI_SDK_PATH_35` to their directories: see [`IlcWasiSdkVersion`](compiling.md#choosing-the-wasi-sdk).
