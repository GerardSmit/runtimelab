# Making an app for a console

This page takes you from nothing to a C# program that runs on a console. It is for homebrew: you need the open toolchain of the console, not an official development kit.

| Console | Result | Tested |
| --- | --- | --- |
| [Nintendo DS](#nintendo-ds) | `.nds` | CI builds two test programs and runs them in melonDS |
| [Nintendo 3DS](#nintendo-3ds) | `.3dsx` | Has run in Citra |
| [GameCube](#gamecube-and-wii) | `.dol` | Has run in Dolphin |
| [Wii](#gamecube-and-wii) | `.dol` | Has run in Dolphin |
| [Wii U](#wii-u) | `.rpx` | Has run in Cemu |
| [PSP](#psp) | `EBOOT.PBP` | Has run in PPSSPP |
| [PS Vita](#ps-vita) | `.vpk` | Has run in Vita3K |
| [Nintendo Switch](#nintendo-switch) | `.nro` | Has run in Eden. There is no download, you build the SDK yourself |

All of them are experimental. None has a test on real hardware in this repository.

`dotnet publish` doesn't support consoles yet, which is planned in [#819](https://github.com/GerardSmit/runtimelab/issues/819). You compile with two scripts, which are the same for each console except for its name:

1. `dotnet build` makes a normal .NET library from your code.
2. `compile.sh` turns the library into object files for the console, with the compiler of this project (ILC).
3. `link.sh` links them with the runtime and a small C program, the *host*, into a file that the console runs.

## Before you start

You need these on every machine, whatever the console is:

- Linux, macOS, or Windows with WSL. The scripts are written for Bash.
- The [.NET 11 SDK](https://dotnet.microsoft.com/download), `git`, `python3`, `unzip` and `tar`.

**1. Get the scripts.** Use the tag of the release that you take the other files from:

```bash
git clone --depth 1 --branch v11.0.1-llvm.6 https://github.com/GerardSmit/runtimelab.git
cd runtimelab
```

**2. Get the compiler.** Download `GerardSmit.NativeAOT.LLVM.Runtime.<machine>.<version>.nupkg` from the same [release](https://github.com/GerardSmit/runtimelab/releases). `<machine>` is the one that you compile on: `linux-x64`, `linux-arm64` or `osx-arm64`. It is a zip file:

```bash
unzip -q ~/Downloads/GerardSmit.NativeAOT.LLVM.Runtime.linux-x64.*.nupkg -d ~/naot/compiler
chmod +x ~/naot/compiler/tools/ilc
export ILC=~/naot/compiler/tools/ilc
```

**3. Get the SDK of the console** from the same release. For the DS that is `nativeaot-llvm-sdk-nds-<version>.tar.gz`:

```bash
mkdir -p ~/naot/nds
tar -xzf ~/Downloads/nativeaot-llvm-sdk-nds-*.tar.gz -C ~/naot/nds
export SDK=~/naot/nds
```

**4. Write a program.** Make a folder outside of the repository, here `~/hello`, with two files.

`Hello.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
</Project>
```

`Hello.cs`:

```csharp
using System;
using System.Runtime.InteropServices;

internal static class Hello
{
    // The host calls this function. 100 means that all went well.
    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
        Console.WriteLine("Hello from C#");
        return 100;
    }
}
```

**5. Build the library:**

```bash
dotnet build ~/hello/Hello.csproj -c Release
export APP=~/hello/bin/Release/net11.0/Hello.dll
```

Now follow the section of your console. Each one starts in the `runtimelab` folder, with `ILC`, `SDK` and `APP` set as above.

## Nintendo DS

| | |
| --- | --- |
| Console SDK | `nativeaot-llvm-sdk-nds` |
| Toolchain | [devkitPro](https://devkitpro.org/wiki/Getting_Started), package group `nds-dev` |
| Emulator | [melonDS](https://melonds.kuribo64.net) |

```bash
sudo dkp-pacman -S nds-dev
export DEVKITPRO=/opt/devkitpro

export OUT=~/hello/nds
bash eng/embedded/package-smoke/compile.sh nds "$APP"
bash eng/embedded/package-smoke/link.sh nds
```

Open `~/hello/nds/app.nds` in melonDS, or copy it to a flash card.

- **Memory:** the DS has 4 MB for the program, its data and the GC. The host gives the GC and the runtime 960 KB. Set `NDS_WINDOW_KB=1024` when you run `link.sh` for more.
- **Stack:** the main thread has 16 KB in the sample host. Deep recursion needs more, see `__stacksize__` in the host.
- Programs that don't fit can load [code from the card](../../eng/embedded/overlays/README.md) when they need it.
- Size options, measurements and more: [the DS in detail](../workflow/building/coreclr/nativeaot-llvm-nds.md).

## Nintendo 3DS

| | |
| --- | --- |
| Console SDK | `nativeaot-llvm-sdk-horizon` (Horizon is the system of the 3DS) |
| Toolchain | [devkitPro](https://devkitpro.org/wiki/Getting_Started), package group `3ds-dev` |
| Emulator | Citra, or one of its successors |

```bash
sudo dkp-pacman -S 3ds-dev
export DEVKITPRO=/opt/devkitpro

export OUT=~/hello/3ds
bash eng/embedded/package-smoke/compile.sh horizon "$APP"
bash eng/embedded/package-smoke/link.sh horizon
```

Open `~/hello/3ds/app.3dsx` in the emulator, or start it from the Homebrew Launcher.

- **Memory:** libctru takes all memory unless the host sets `__ctru_heap_size` and `__ctru_linear_heap_size`. The GC gets what is left.
- **Threads:** managed code runs on core 0 only. A thread that your own C code made must not end after it called C#.
- **Smaller program:** put `LLVM_OPTIMIZATION=Oz` in front of `compile.sh`.
- [The 3DS in detail](../workflow/building/coreclr/nativeaot-llvm-horizon.md)

## GameCube and Wii

| | GameCube | Wii |
| --- | --- | --- |
| Console SDK | `nativeaot-llvm-sdk-gamecube` | `nativeaot-llvm-sdk-wii` |
| Name for the scripts | `gamecube` | `wii` |
| Toolchain | [devkitPro](https://devkitpro.org/wiki/Getting_Started), `gamecube-dev` | devkitPro, `wii-dev` |
| Emulator | [Dolphin](https://dolphin-emu.org) | Dolphin |

For the Wii:

```bash
sudo dkp-pacman -S wii-dev
export DEVKITPRO=/opt/devkitpro

export OUT=~/hello/wii
bash eng/embedded/package-smoke/compile.sh wii "$APP"
bash eng/embedded/package-smoke/link.sh wii
```

For the GameCube, use its SDK, install `gamecube-dev` and write `gamecube` instead of `wii` in the last three lines.

Open `app.dol` in Dolphin, or start it with a homebrew launcher.

- **Memory:** the runtime takes 16 MB on the Wii and 6 MB on the GameCube. A host sets `_nativeaot_memory_size` to change it.
- **Byte order:** these consoles are big-endian. Code that reads files of a PC has to use `BinaryPrimitives` with the right byte order.
- **Stack:** the runtime takes the main stack to be 128 KB. A host with another size defines `_nativeaot_main_stack_size`.
- [The Wii and GameCube in detail](../workflow/building/coreclr/nativeaot-llvm-wii.md)

## Wii U

| | |
| --- | --- |
| Console SDK | `nativeaot-llvm-sdk-wiiu` |
| Toolchain | [devkitPro](https://devkitpro.org/wiki/Getting_Started), package group `wiiu-dev` |
| Emulator | [Cemu](https://cemu.info) |

```bash
sudo dkp-pacman -S wiiu-dev
export DEVKITPRO=/opt/devkitpro

export OUT=~/hello/wiiu
bash eng/embedded/package-smoke/compile.sh wiiu "$APP"
bash eng/embedded/package-smoke/link.sh wiiu
```

Open `~/hello/wiiu/app.rpx` in Cemu, or start it with a homebrew launcher.

- **Memory:** the runtime takes 128 MB. A host sets `_nativeaot_memory_size` to change it.
- **Threads:** managed code runs on CPU 1 only. The sample host starts a thread there. Don't move it.
- **Byte order:** big-endian, as on the Wii.
- [The Wii U in detail](../workflow/building/coreclr/nativeaot-llvm-wiiu.md)

## PSP

| | |
| --- | --- |
| Console SDK | `nativeaot-llvm-sdk-psp` |
| Toolchain | [pspdev](https://pspdev.github.io), and libraries that you build once with a script |
| Also install | clang and LLVM 22 with their headers, `cmake`, `ninja`, `curl`, `perl` |
| Emulator | [PPSSPP](https://www.ppsspp.org) |

The libraries of pspdev use other calling conventions than LLVM. The script builds them again, which takes about 5 minutes. You do this once:

```bash
export PSPDEV=/usr/local/pspdev PATH="/usr/local/pspdev/bin:$PATH"
export LLVM_BIN=/usr/lib/llvm-22/bin
export PSP_O32=~/naot/psp-o32
bash eng/embedded/psp/build-o32-sysroot.sh "$PSP_O32"
```

Then for each program:

```bash
export OUT=~/hello/psp
bash eng/embedded/package-smoke/compile.sh psp "$APP"
bash eng/embedded/package-smoke/link.sh psp
```

Open `~/hello/psp/EBOOT.PBP` in PPSSPP. On a PSP with custom firmware, copy it to its own folder in `PSP/GAME`. `Console.WriteLine` writes to the log of PPSSPP, not to the screen.

- **Memory:** the first model has 24 MB for a program, later ones 52 MB. The runtime takes 8 MB, which `_nativeaot_memory_size` in the host changes.
- **`double` is slow:** the PSP only has hardware for `float`.
- **Your own C code** has to be compiled with `$PSP_O32/bin/psp-o32-clang`, not with the gcc of pspdev.
- [The PSP in detail](../workflow/building/coreclr/nativeaot-llvm-psp.md)

## PS Vita

| | |
| --- | --- |
| Console SDK | `nativeaot-llvm-sdk-vita` |
| Toolchain | [VitaSDK](https://vitasdk.org) |
| Emulator | [Vita3K](https://vita3k.org) |

```bash
export VITASDK=/usr/local/vitasdk PATH="/usr/local/vitasdk/bin:$PATH"

export OUT=~/hello/vita
bash eng/embedded/package-smoke/compile.sh vita "$APP"
bash eng/embedded/package-smoke/link.sh vita
```

Install `~/hello/vita/app.vpk` in Vita3K, or on a Vita with VitaShell. The program has the title ID `NAOT00001`, which `link.sh` sets: give your own program another one. `Console.WriteLine` writes to the log, not to the screen.

- **Memory:** the runtime takes 64 MB, which `_nativeaot_memory_size` in the host changes.
- **Threads:** managed code can use the three cores for programs. The priority number of a thread that calls C# has to be above 64.
- [The PS Vita in detail](../workflow/building/coreclr/nativeaot-llvm-vita.md)

## Nintendo Switch

Releases have no SDK for the Switch, and the scripts above don't support it. You build the SDK from this repository and link by hand:

1. Install [devkitPro](https://devkitpro.org/wiki/Getting_Started) with the package group `switch-dev`, clang 22, `cmake` and `ninja`.
2. [Build the SDK](../workflow/building/coreclr/nativeaot-llvm-switch.md#build-the-sdk).
3. [Compile and link your program](../workflow/building/coreclr/nativeaot-llvm-switch.md#compile-and-link-an-application) with the commands on that page.
4. Write a host that meets [its requirements](../workflow/building/coreclr/nativeaot-llvm-switch.md#host-requirements).

## Making it your own program

The host of the sample, [`host.c`](../../eng/embedded/package-smoke/host.c), only shows text and calls one C# function. For a game you write your own host with the libraries of the console, for graphics, sound and input:

- Copy `host.c` and `link.sh`. In `link.sh`, change the path of the host and add your own files and libraries to the link.
- Export as many C# functions as you want with `[UnmanagedCallersOnly(EntryPoint = "...")]`, for example `game_start` and `game_frame`, and call them from C.
- Call C functions from C# with `[DllImport("__Internal")]`:

  ```csharp
  [DllImport("__Internal", EntryPoint = "draw_sprite")]
  static extern void DrawSprite(int id, float x, float y);
  ```

- If your library uses other assemblies, give `compile.sh` all references after your DLL: `"-r:$SDK/llvm/*.dll" "-r:$SDK/framework/*.dll" -r:Other.dll`.

## What doesn't work

- No sockets and `HttpClient`, no compression, no culture data.
- Files: reading and writing works on the devices that the host has mounted. Listing, creating and deleting folders doesn't.
- `RandomNumberGenerator` and `Guid.NewGuid` throw on the 3DS, GameCube, Wii and Switch, which have no secure random source. Use `Random`.
- `Marshal.GetFunctionPointerForDelegate` throws, except for a small number of delegates on the 3DS. Use `[UnmanagedCallersOnly]` functions and their address.
- `System.Text.Json` needs a [source generator](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation), because the scripts turn reflection for it off.
- Exceptions have no stack trace, because the scripts leave that data out.
- A crash in native code ends the program without a message.

## Problems

| What you see | What to do |
| --- | --- |
| `Permission denied` for `ilc` | Run `chmod +x "$ILC"`. |
| `cannot find -lRuntime.Llvm` | `SDK` has to be the folder with `libRuntime.Llvm.a` in it, of the right console. |
| `undefined reference to SystemNative_...` | Your code, or a library, uses a part of .NET that the consoles don't have. |
| `undefined reference to package_smoke_run` | The C# function is missing, or has another `EntryPoint`. |
| `region ... overflowed` on the DS | The program is too large. See the [size options](../workflow/building/coreclr/nativeaot-llvm-nds.md#comparing-size-profiles). |
| `GC heap initialization failed` | The memory of the runtime is too small: raise `_nativeaot_memory_size`. |

## Building the console SDK yourself

You only need this to change the runtime. See [Embedded platforms](../workflow/building/coreclr/nativeaot-llvm-embedded.md), which also explains how the parts fit together.
