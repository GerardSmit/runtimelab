# Making an app for a console

This page takes you from nothing to a C# program that runs on a console. It is for homebrew: you need the open toolchain of the console, not an official development kit.

| Console | `-r` | Result | Tested |
| --- | --- | --- | --- |
| [Nintendo DS](#nintendo-ds) | `nds` | `.nds` | CI publishes an app and runs it in melonDS |
| [Nintendo 3DS](#nintendo-3ds) | `3ds` | `.3dsx` | CI publishes an app. The runtime has run in Citra |
| [GameCube](#gamecube-and-wii) | `gamecube` | `.dol` | CI publishes an app. The runtime has run in Dolphin |
| [Wii](#gamecube-and-wii) | `wii` | `.dol` | CI publishes an app. The runtime has run in Dolphin |
| [Wii U](#wii-u) | `wiiu` | `.rpx` | CI publishes an app. The runtime has run in Cemu |
| [PSP](#psp) | `psp` | `EBOOT.PBP` | CI publishes an app. The runtime has run in PPSSPP |
| [PS Vita](#ps-vita) | `vita` | `.vpk` | CI publishes an app. The runtime has run in Vita3K |
| [Nintendo Switch](#nintendo-switch) | | `.nro` | The runtime has run in Eden. There is no package, you build the SDK yourself |

All of them are experimental. None has a test on real hardware in this repository.

## Your first program

You need the [.NET 11 SDK](https://dotnet.microsoft.com/download) and the toolchain of the console, which its section below names. The machine can be Windows x64, Linux or an Apple silicon Mac, as far as the toolchain supports it. The PSP needs Linux, macOS or WSL.

`Hello.csproj`:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/11.0.1-llvm.6">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
```

`Program.cs`:

```csharp
System.Console.WriteLine("Hello from C#");
```

```
dotnet publish -r nds
```

The program is `bin/Release/net11.0/nds/publish/Hello.nds`. `dotnet run` runs the same app on the PC.

Python 3 is optional. With it, the build checks that the program only has instructions that the processor of the console knows, and corrects some in the libraries of the DS and 3DS toolchains.

## Settings

| Property | Meaning | Default |
| --- | --- | --- |
| `ConsoleTitle`, `ConsoleDescription`, `ConsoleAuthor` | The texts that the menu of the console shows. GameCube, Wii and Wii U files have none, and the PSP and the PS Vita only show the title | The assembly name, the title, `Authors` |
| `ConsoleIcon` | DS: a `.bmp` of 32x32 pixels with 16 colors. 3DS: a `.png` of 48x48. PSP: 144x80. PS Vita: 128x128 with a palette | The icon of the toolchain, if it has one |
| `ConsoleMemorySize` | The bytes for the objects of C# (the GC) and the runtime. The 3DS has no such setting: the GC gets what is left | See the consoles |
| `ConsoleStackSize` | The bytes of the stack of `Main`. Not on the GameCube and Wii | 16 KB on the DS, 512 KB on the Wii U, 256 KB on the others |
| `ConsoleNativeHeapSize` | The bytes for `malloc` of C code and the native part of the runtime, on the 3DS, PSP and PS Vita | 6 MB on the 3DS, 4 MB on the PSP |
| `ConsoleLinearHeapSize` | 3DS: the bytes for the memory of the GPU | 2 MB |
| `ConsoleTitleId` | PS Vita: four capital letters and five digits. Two programs with the same ID replace each other | `NAOT` and digits that depend on the assembly name |
| `OptimizationPreference` | `Speed` for faster and larger code, `Size` for smaller code on the 3DS. The DS always has small code | |

A setting that the console doesn't have gives the warning `NAOTLLVM028`.

### The same code on the PC

`dotnet build` and `dotnet run` build the project for the PC, so you can try the logic of a program there. Code for the consoles only goes in `#if CONSOLE`, and code for one console in `#if CONSOLE_NDS`, `CONSOLE_3DS`, `CONSOLE_GAMECUBE`, `CONSOLE_WII`, `CONSOLE_WIIU`, `CONSOLE_PSP` or `CONSOLE_VITA`:

```csharp
#if CONSOLE
    [DllImport("__Internal", EntryPoint = "draw_sprite")]
    static extern void DrawSprite(int id, float x, float y);
#else
    static void DrawSprite(int id, float x, float y) => Console.WriteLine($"Sprite {id} at {x}, {y}");
#endif
```

## Nintendo DS

Install [devkitPro](https://devkitpro.org/wiki/Getting_Started) with the package group `nds-dev`, and set `DEVKITPRO` to its directory if it is not in the default one. Open the `.nds` file in [melonDS](https://melonds.kuribo64.net), or copy it to a flash card.

- **Memory:** the DS has 4 MB for the program, its data and the GC. The GC and the runtime get 960 KB.
- **Stack:** 16 KB. Deep recursion needs more.
- Programs that don't fit can load [code from the card](../../eng/embedded/overlays/README.md) when they need it. The MSBuild SDK doesn't support that yet.
- Size options, measurements and more: [the DS in detail](../workflow/building/coreclr/nativeaot-llvm-nds.md).

## Nintendo 3DS

Install [devkitPro](https://devkitpro.org/wiki/Getting_Started) with the package group `3ds-dev`. Open the `.3dsx` file in Citra or one of its successors, or start it from the Homebrew Launcher.

- **Memory:** the GC gets what `ConsoleNativeHeapSize` and `ConsoleLinearHeapSize` leave.
- **Threads:** managed code runs on core 0 only. A thread that your own C code made must not end after it called C#.
- [The 3DS in detail](../workflow/building/coreclr/nativeaot-llvm-horizon.md)

## GameCube and Wii

Install [devkitPro](https://devkitpro.org/wiki/Getting_Started) with the package group `gamecube-dev` or `wii-dev`. Open the `.dol` file in [Dolphin](https://dolphin-emu.org), or start it with a homebrew launcher.

- **Memory:** the runtime takes 16 MB on the Wii and 6 MB on the GameCube.
- **Byte order:** these consoles are big-endian. Code that reads files of a PC has to use `BinaryPrimitives` with the right byte order.
- **Stack:** the runtime takes the main stack to be 128 KB. A host with another size defines `_nativeaot_main_stack_size`.
- [The Wii and GameCube in detail](../workflow/building/coreclr/nativeaot-llvm-wii.md)

## Wii U

Install [devkitPro](https://devkitpro.org/wiki/Getting_Started) with the package group `wiiu-dev`. Open the `.rpx` file in [Cemu](https://cemu.info), or start it with a homebrew launcher. The text appears when `Main` has ended.

- **Memory:** the runtime takes 128 MB.
- **Threads:** managed code runs on CPU 1 only. The default host starts a thread there. Don't move it.
- **Byte order:** big-endian, as on the Wii.
- [The Wii U in detail](../workflow/building/coreclr/nativeaot-llvm-wiiu.md)

## PSP

Install [pspdev](https://pspdev.github.io) and set `PSPDEV` to its directory. Its libraries use other calling conventions than LLVM, so a script builds them again. You do this once, with clang and LLVM 22 with their headers, `cmake`, `ninja`, `curl` and `perl`. It takes about 5 minutes:

```bash
git clone --depth 1 --branch v11.0.1-llvm.6 https://github.com/GerardSmit/runtimelab.git
export PSPDEV=/usr/local/pspdev PATH="/usr/local/pspdev/bin:$PATH"
export LLVM_BIN=/usr/lib/llvm-22/bin
export PSP_O32=~/psp-o32
bash runtimelab/eng/embedded/psp/build-o32-sysroot.sh "$PSP_O32"
```

`PSPDEV` and `PSP_O32` have to be set when you publish. Open `EBOOT.PBP` in [PPSSPP](https://www.ppsspp.org). On a PSP with custom firmware, copy it to its own folder in `PSP/GAME`. `Console.WriteLine` writes to the log of PPSSPP, not to the screen.

- **Memory:** the first model has 24 MB for a program, later ones 52 MB. The runtime takes 8 MB.
- **`double` is slow:** the PSP only has hardware for `float`.
- [The PSP in detail](../workflow/building/coreclr/nativeaot-llvm-psp.md)

## PS Vita

Install [VitaSDK](https://vitasdk.org), the regular build and not the one named `softfp`, and set `VITASDK` to its directory. Install the `.vpk` file in [Vita3K](https://vita3k.org), or on a Vita with VitaShell. `Console.WriteLine` writes to the log, not to the screen.

- **Memory:** the runtime takes 64 MB, and newlib's heap 128 MB unless `ConsoleNativeHeapSize` says otherwise.
- **Threads:** managed code can use the three cores for programs. The priority number of a thread that calls C# has to be above 64.
- [The PS Vita in detail](../workflow/building/coreclr/nativeaot-llvm-vita.md)

## Nintendo Switch

There is no package for the Switch. You build the SDK from this repository and link by hand:

1. Install [devkitPro](https://devkitpro.org/wiki/Getting_Started) with the package group `switch-dev`, clang 22, `cmake` and `ninja`.
2. [Build the SDK](../workflow/building/coreclr/nativeaot-llvm-switch.md#build-the-sdk).
3. [Compile and link your program](../workflow/building/coreclr/nativeaot-llvm-switch.md#compile-and-link-an-application) with the commands on that page.
4. Write a host that meets [its requirements](../workflow/building/coreclr/nativeaot-llvm-switch.md#host-requirements).

## Making a game

The default host opens a text console, runs `Main`, and waits until you press Start (or Reset on the GameCube and Wii, and HOME on the Wii U). A game brings its own host in C, which uses the libraries of the console for graphics, sound and input and calls C# for each frame. This one is for the DS:

`Game.csproj`:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/11.0.1-llvm.6">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <ConsoleTitle>My game</ConsoleTitle>
  </PropertyGroup>

  <ItemGroup>
    <NativeSource Include="native/main.c" />
  </ItemGroup>
</Project>
```

`Game.cs`:

```csharp
using System.Runtime.InteropServices;

internal static class Game
{
    private static int s_x;

    // Called by main.c. The first call starts the runtime.
    [UnmanagedCallersOnly(EntryPoint = "game_frame")]
    public static void Frame(int left, int right)
    {
        s_x += right - left;
        DrawPlayer(s_x);
    }

    [DllImport("__Internal", EntryPoint = "draw_player")]
    private static extern void DrawPlayer(int x);
}
```

`native/main.c`:

```c
#include <nds.h>
#include <stdio.h>

// The stack of the main thread, and the memory for the GC and the runtime.
unsigned int __stacksize__ = 16 * 1024;
unsigned int _nativeaot_memory_size = 960 * 1024;

extern void game_frame(int left, int right);

void draw_player(int x)
{
    printf("\x1b[10;0HPlayer at %d   ", x);
}

int main(void)
{
    consoleDemoInit();
    // The clock of the runtime.
    tickInit();
    for (;;)
    {
        swiWaitForVBlank();
        scanKeys();
        int keys = keysHeld();
        game_frame((keys & KEY_LEFT) != 0, (keys & KEY_RIGHT) != 0);
    }
}
```

`dotnet publish -r nds` makes the `.nds` file. Things to know:

- A host of your own sets the sizes itself, so `ConsoleMemorySize` and the others don't change them. The [default host](../../src/coreclr/nativeaot/Sdk/Console/host.c) shows how for each console. The Wii U also needs the calls to C# on CPU 1.
- An exception that leaves a function with `[UnmanagedCallersOnly]` ends the program, so catch what you expect.
- To keep `Main` in C#, leave `OutputType` at `Exe` and set `ConsoleDefaultHost` to `false`. Your `main` in C then calls `int nativeaot_main(int argc, char **argv)`, which runs the C# one. The host also has to define `void SystemNative_Exit(int32_t code)`, which `Environment.Exit` calls.

More files, libraries and options:

```xml
<ItemGroup>
  <NativeSource Include="native/*.c;native/*.cpp" />
  <NativeIncludePath Include="native/include" />
  <NativeLibrary Include="native/libmusic.a" />
  <LinkerArg Include="-lcitro2d -lcitro3d" />
</ItemGroup>
```

`NativeCompileArgs` has options for the C and C++ compiler, and the `CompileArgs` metadata of a `NativeSource` item those for one file. For the PSP, clang compiles these files, for the other consoles GCC.

## What doesn't work

- No sockets and `HttpClient`, no compression, no culture data.
- Files: reading and writing works on the devices that the host has mounted. Listing, creating and deleting folders doesn't.
- `RandomNumberGenerator` and `Guid.NewGuid` throw on the 3DS, GameCube, Wii and Switch, which have no secure random source. Use `Random`.
- `Marshal.GetFunctionPointerForDelegate` throws, except for a small number of delegates on the 3DS. Use `[UnmanagedCallersOnly]` functions and their address.
- `System.Text.Json` needs a [source generator](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation), because reflection for it is off. `JsonSerializerIsReflectionEnabledByDefault` turns it on, for a larger program.
- Exceptions have no stack trace, because that data is left out. `StackTraceSupport` adds it, except on the DS.
- A crash in native code ends the program without a message.

## Problems

| What you see | What to do |
| --- | --- |
| `NAOTLLVM021` | The toolchain is not where the environment variable in the message says. |
| `NU1101` for `GerardSmit.NativeAOT.LLVM.Runtime.<console>` | Nightly builds have no packages for the consoles. Use a release. |
| `undefined reference to SystemNative_...` | Your code, or a library, uses a part of .NET that the consoles don't have. |
| `undefined reference to` a function of yours | The `EntryPoint` of the C# function has another name, or the C file is not a `NativeSource` item. |
| `NAOTLLVM024` | A project with `OutputType` `Library`, or with `ConsoleDefaultHost` `false`, needs a C file with `main`. |
| `region ... overflowed` on the DS | The program is too large. See the [size options](../workflow/building/coreclr/nativeaot-llvm-nds.md#comparing-size-profiles). |
| `GC heap initialization failed` | The memory of the runtime is too small: raise `ConsoleMemorySize`. |

## Building the console SDK yourself

You only need this to change the runtime. See [Embedded platforms](../workflow/building/coreclr/nativeaot-llvm-embedded.md), which also explains how the parts fit together.
