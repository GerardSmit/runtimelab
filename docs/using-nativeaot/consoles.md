# Making an app for a console

This page takes you from nothing to a C# program that runs on a console. It is for homebrew: you need the open toolchain of the console, not an official development kit.

| Console | `-r` | Result | Tested |
| --- | --- | --- | --- |
| [Nintendo DS](#nintendo-ds) | `nds` | `.nds` | CI publishes an app and runs it in melonDS |
| [Nintendo 3DS](#nintendo-3ds) | `3ds` | `.3dsx` | CI publishes an app and the sample and runs them in Azahar |
| [GameCube](#gamecube-and-wii) | `gamecube` | `.dol` | CI publishes an app and the sample and runs them in Dolphin |
| [Wii](#gamecube-and-wii) | `wii` | `.dol` | CI publishes an app and the sample and runs them in Dolphin |
| [Wii U](#wii-u) | `wiiu` | `.rpx` | CI publishes an app and the sample and runs them in Cemu |
| [PSP](#psp) | `psp` | `EBOOT.PBP` | CI publishes an app and the sample and runs them in PPSSPP |
| [PS Vita](#ps-vita) | `vita` | `.vpk` | CI publishes an app. The runtime has run in Vita3K |
| [Windows CE](#windows-ce) (Pocket PC and Windows Mobile) | `wince` | `.exe` | CI publishes an app and the sample and runs them in a patched PocketHLE. A test program and the sample have run on a Pocket PC |
| [Nintendo Switch](#nintendo-switch) | | `.nro` | The runtime has run in Eden. There is no package, you build the SDK yourself |

All of them are experimental. CI has no real hardware. Only Windows CE has results from a device, [one Pocket PC](#windows-ce).

## Your first program

You need the [.NET 11 SDK](https://dotnet.microsoft.com/download) and the toolchain of the console, which its section below names. The machine can be Windows x64, Linux or an Apple silicon Mac, as far as the toolchain supports it. The PSP needs Linux, macOS or WSL.

`Hello.csproj`:

```xml
<Project Sdk="GerardSmit.NativeAOT.LLVM/11.0.1-llvm.6">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
```

`Program.cs`:

```csharp
Console.WriteLine("Hello from C#");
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

`dotnet build` and `dotnet run` build the project for the PC, so you can try the logic of a program there. Code for the consoles only goes in `#if CONSOLE`, and code for one console in `#if CONSOLE_NDS`, `CONSOLE_3DS`, `CONSOLE_GAMECUBE`, `CONSOLE_WII`, `CONSOLE_WIIU`, `CONSOLE_PSP`, `CONSOLE_VITA` or `CONSOLE_WINCE`:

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

Install [devkitPro](https://devkitpro.org/wiki/Getting_Started) with the package group `3ds-dev`. Open the `.3dsx` file in [Azahar](https://azahar-emu.org), or start it from the Homebrew Launcher.

- **Memory:** the GC gets what `ConsoleNativeHeapSize` and `ConsoleLinearHeapSize` leave.
- **Threads:** managed code runs on core 0 only. A thread that your own C code made must not end after it called C#.
- **Network:** `Socket`, `TcpClient`, `TcpListener`, `UdpClient`, `Dns` and `HttpClient` work over IPv4, on the connection of the console's own settings. `https` does not work yet. The first use takes 1 MB of the native heap. A program that uses `HttpClient` is about 5 MB larger, and one with `TcpClient` 1 MB. This ran in an emulator only, not on a console. [Details](../workflow/building/coreclr/nativeaot-llvm-horizon.md#sockets).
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
- **Cemu:** start it with `--force-interpreter`. Its recompiler gets an atomic instruction wrong, and an app then ends with "Out of memory" ([issue #928](https://github.com/GerardSmit/runtimelab/issues/928)).
- **Network:** `Socket`, `TcpClient`, `TcpListener`, `UdpClient`, `Dns` and `HttpClient` work over IPv4, on the connection of the console's own settings. `https` does not work. A program that uses `HttpClient` is about 4 MB larger, and one with `TcpClient` 0.8 MB. This ran in an emulator only, not on a console. [Details](../workflow/building/coreclr/nativeaot-llvm-wiiu.md#sockets).
- [The Wii U in detail](../workflow/building/coreclr/nativeaot-llvm-wiiu.md)

## PSP

Install [pspdev](https://pspdev.github.io) and set `PSPDEV` to its directory. You also need clang and LLVM 22 with their headers (on Ubuntu `clang-22` and `llvm-22-dev` from [apt.llvm.org](https://apt.llvm.org)), on the `PATH` or in the directory that `LLVM_BIN` names.

The libraries of pspdev use other calling conventions than LLVM, so the runtime package carries them built again with clang, with their licenses. pthread-embedded, which every app links, is under the [LGPL](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html): its source is in the package, and if you pass on an app, read what the license asks of you. The first publish of a project makes the tools of this machine from the package, which takes a few seconds. To use a sysroot that you build yourself with `eng/embedded/psp/build-o32-sysroot.sh`, set `PSP_O32` to its directory.

`PSPDEV` has to be set when you publish. Open `EBOOT.PBP` in [PPSSPP](https://www.ppsspp.org). On a PSP with custom firmware, copy it to its own folder in `PSP/GAME`. `Console.WriteLine` writes to the log of PPSSPP, not to the screen.

- **Memory:** the first model has 24 MB for a program, later ones 52 MB. The runtime takes 8 MB.
- **`double` is slow:** the PSP only has hardware for `float`.
- [The PSP in detail](../workflow/building/coreclr/nativeaot-llvm-psp.md)

## PS Vita

Install [VitaSDK](https://vitasdk.org), the regular build and not the one named `softfp`, and set `VITASDK` to its directory. Use a version of August 2026 or later: with an older one, an app of an unlucky size fails to publish with "Cannot allocate ... bytes for SCE data". Install the `.vpk` file in [Vita3K](https://vita3k.org), or on a Vita with VitaShell. `Console.WriteLine` writes to the log, not to the screen.

- **Memory:** the runtime takes 64 MB, and newlib's heap 128 MB unless `ConsoleNativeHeapSize` says otherwise.
- **Threads:** managed code can use the three cores for programs. The priority number of a thread that calls C# has to be above 64.
- [The PS Vita in detail](../workflow/building/coreclr/nativeaot-llvm-vita.md)

## Windows CE

For Pocket PC 2003, Windows Mobile and other devices with Windows CE 4.2 or later on an ARM processor. Install [LLVM](https://releases.llvm.org) with clang and lld, and set `LLVM_BIN` to the directory of its programs if it is not in the default one. Copy the `.exe` file to the device and tap it. The default host shows the output of `Console.WriteLine` in a window. "OK" in the title bar ends the program.

- **Tested on one device:** a test program and the [console game](../../samples/ConsoleGame) ran on an ASUS MyPal A620 with Pocket PC 2003. The program checked exceptions, generics, floating point, the GC, threads, tasks, a file and the clock. Windows Mobile 5 and 6 and other processors have not been tried. The tests in CI run in an emulator that we patched to follow the documentation of Windows CE. Please report what you see on your device.
- **Output in a file:** to get the text of `Console.WriteLine` off the device, add a C file to the project that names a log file:

  ```xml
  <NativeSource Include="log.c" />
  ```

  ```c
  const char* wince_log_file = "log.txt";
  ```

  The file is in the folder of the program, unless the name starts with a slash, as in `/My Documents/log.txt`. Each run starts a new file. Every write goes to the storage at once, so the file also has the last lines of a program that crashed.
- **Processor:** ARMv4T or later, such as the ARM920T and XScale. The StrongARM of the first Pocket PCs does not work.
- **Other devices with Windows CE 5.0 or 6.0:** the program should also load on ARM11 devices such as the Zune players, but nobody has tried that. Starting a program on a device without a desktop is up to your own tools, and so are its screen, buttons and sound. [What we checked](../workflow/building/coreclr/nativeaot-llvm-wince.md#windows-ce-50-and-60-on-arm11).
- **Floating point:** `<IlcInstructionSet>vfp2</IlcInstructionSet>` in the project makes C# use the VFP of an ARM11, which takes far fewer instructions. The program then no longer runs on processors without VFP, such as the ARM920T and XScale. [Numbers and risks](../workflow/building/coreclr/nativeaot-llvm-wince.md#vfp).
- **64-bit arguments:** pass a `long` or `ulong` to a function of Windows as two 32-bit arguments, the low half first. Windows CE can expect it in other registers than our code uses.
- **Memory:** the GC takes up to 32 MB. The program, its stacks and the memory of C code share another 32 MB, the limit of Windows CE up to version 5.
- **Windows functions:** C# calls them with `[DllImport("coredll.dll")]`. Some versions of Windows CE export them by number only, and then it needs that, such as `EntryPoint = "#535"` for `GetTickCount`. Windows CE does not align the stack for a function that it calls back, so it must not get the address of a C# function directly. For a window procedure, `wince.h` of the runtime package has a stub that aligns the stack. `wince_get_window_entry` returns its address, for the window class, and the stub calls your `[UnmanagedCallersOnly(EntryPoint = "wince_window_proc")]` function. Other callbacks have to be C code.
- **Network:** `Socket`, `TcpClient`, `TcpListener`, `UdpClient`, `Dns` and `HttpClient` work over IPv4. Start the connection, such as Wi-Fi, on the device first. A program that uses `HttpClient` is about 5 MB larger, and one with `TcpClient` 1 MB. This ran in an emulator only, not on a device. [Details](../workflow/building/coreclr/nativeaot-llvm-wince.md#sockets).
- **https:** works for clients, with TLS 1.2 and 1.3. The device has no list of trusted certificates that we can use, so the program brings its own, for example the root certificate of your server as a PEM file:

  ```csharp
  X509ChainPolicy policy = new() { TrustMode = X509ChainTrustMode.CustomRootTrust };
  policy.CustomTrustStore.ImportFromPemFile("roots.pem");
  using HttpClient client = new(new SocketsHttpHandler
  {
      SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy }
  });
  ```

  Without this, every certificate is refused. The clock of the device must be right, because certificates have dates: the error says so if that is the cause. [Details](../workflow/building/coreclr/nativeaot-llvm-wince.md#tls).
- No icons or resources yet.
- [Windows CE in detail](../workflow/building/coreclr/nativeaot-llvm-wince.md)

## Nintendo Switch

There is no package for the Switch. You build the SDK from this repository and link by hand:

1. Install [devkitPro](https://devkitpro.org/wiki/Getting_Started) with the package group `switch-dev`, clang 22, `cmake` and `ninja`.
2. [Build the SDK](../workflow/building/coreclr/nativeaot-llvm-switch.md#build-the-sdk).
3. [Compile and link your program](../workflow/building/coreclr/nativeaot-llvm-switch.md#compile-and-link-an-application) with the commands on that page.
4. Write a host that meets [its requirements](../workflow/building/coreclr/nativeaot-llvm-switch.md#host-requirements).

## Making a game

`OutputType` decides how the app starts:

| `OutputType` | Start |
| --- | --- |
| `Exe` | A text console for `Console.WriteLine`. After `Main`, the app waits until you press Start (or Reset on the GameCube and Wii, HOME on the Wii U, and OK on Windows CE) |
| `WinExe` | No text console: for games and apps that draw on the screen themselves |
| `Library` | [A host of your own](#a-host-of-your-own) |

```xml
<OutputType Condition="'$(RuntimeIdentifier)' != ''">WinExe</OutputType>
```

The condition is for `dotnet run` on the PC: Windows shows no text of a `WinExe`.

### C files and libraries

```xml
<ItemGroup>
  <NativeSource Include="native/*.c;native/*.cpp" />
  <NativeIncludePath Include="native/include" />
  <NativeLibrary Include="native/libmusic.a" />
  <LinkerArg Include="-lcitro2d -lcitro3d" />
</ItemGroup>
```

`NativeCompileArgs` has options for the C and C++ compiler, and the `CompileArgs` metadata of a `NativeSource` item those for one file. For the PSP, clang compiles these files, for the other consoles GCC.

With devkitPro, the build also finds what its package manager installs in `portlibs`, so `-lpng -lz` is enough for a library there.

### A host of your own

For a game whose loop is in C and calls C# for each frame. This one is for the DS:

<details>
<summary><code>Game.csproj</code>: the project</summary>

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

</details>

<details>
<summary><code>Game.cs</code>: the C# side</summary>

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

</details>

<details>
<summary><code>native/main.c</code>: the host</summary>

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

</details>

`dotnet publish -r nds` makes the `.nds` file. Things to know:

- A host of your own sets the sizes itself, so `ConsoleMemorySize` and the others only change the macros that it can use, such as `NATIVEAOT_MEMORY_SIZE`. The [default host](../../src/coreclr/nativeaot/Sdk/Console/host.c) shows how for each console. The Wii U also needs the calls to C# on CPU 1.
- An exception that leaves a function with `[UnmanagedCallersOnly]` ends the program, so catch what you expect.
- To keep `Main` in C#, set `OutputType` to `WinExe` and `ConsoleDefaultHost` to `false`. Your `main` in C then calls `int nativeaot_main(int argc, char **argv)`, which runs the C# one. The host also has to define `void SystemNative_Exit(int32_t code)`, which `Environment.Exit` calls.

## Drawing

.NET has no graphics for the consoles. You draw with the C library that people use on that console, and C# calls it. [samples/ConsoleGame](../../samples/ConsoleGame/README.md) is a small game that does this on all of them: one C# file has the game, and one C file for each console has the drawing.

| Console | Library | `LinkerArg` | In the package group |
| --- | --- | --- | --- |
| Nintendo DS | gl2d, a part of libnds that draws in 2D with the 3D chip | | yes |
| Nintendo 3DS | citro2d | `-lcitro2d -lcitro3d` | yes |
| GameCube, Wii | GX, a part of libogc | | yes |
| Wii U | SDL2, which draws with GX2 | `-lSDL2` | no, install `wiiu-sdl2` |
| PSP | sceGu, a part of pspsdk | `-lpspgu -lpspge -lpspdisplay` | in the runtime package |
| PS Vita | vita2d, which draws with SceGxm | `-lvita2d` and the stubs of the system | see [VitaSDK](https://vitasdk.org) |

CI publishes the sample for every console, runs the ones for the DS, 3DS, PSP, GameCube, Wii and Wii U in melonDS, Azahar, PPSSPP, Dolphin and Cemu and checks the picture. On the other consoles, the sample has only been built. It has not run in an emulator or on a console.

How it works:

- Write a few C functions that do what your game needs, such as "fill a rectangle", and call those from C#. Many functions in the headers of these libraries are `static inline` or macros. They don't exist in the library, so `[DllImport]` can't find them, and a C function of your own has to call them.
- Call C as little as possible in a frame. A call is cheap, but one that draws 100 rectangles is faster than 100 calls.
- Give C memory that stays in its place: use `fixed` for an array, and copy it in C if the graphics chip reads it after the call.
- Colors, textures and the order of their pixels differ between the consoles. The sample uses one format in C# and converts it in C.

The C# side is the same on every console:

```csharp
internal static class Screen
{
    [DllImport("__Internal", EntryPoint = "screen_clear")]
    public static extern void Clear(uint color);

    [DllImport("__Internal", EntryPoint = "screen_fill")]
    public static extern void Fill(int x, int y, int width, int height, uint color);

    [DllImport("__Internal", EntryPoint = "screen_show")]
    public static extern int Show();
}
```

A frame is then `Screen.Clear(...)`, some calls to `Screen.Fill(...)` and `Screen.Show()`, which waits for the display.

The parts below are the C side of these three functions, without the start of the program and the buttons. The sample has the whole files.

<details>
<summary>Nintendo DS: gl2d</summary>

gl2d is in libnds, which is always linked. Colors have 5 bits for each part, and the screen has 256x192 pixels.

```c
#include <nds.h>
#include <gl2d.h>

#define COLOR(c) RGB15((c) >> 19 & 31, (c) >> 11 & 31, (c) >> 3 & 31)

void screen_open(void)
{
    videoSetMode(MODE_0_3D);
    vramSetBankA(VRAM_A_TEXTURE);
    glScreen2D();
}

void screen_clear(uint32_t c)
{
    glClearColor(c >> 19 & 31, c >> 11 & 31, c >> 3 & 31, 31);
    glBegin2D();
}

void screen_fill(int x, int y, int width, int height, uint32_t c)
{
    glBoxFilled(x, y, x + width - 1, y + height - 1, COLOR(c));
}

int screen_show(void)
{
    glEnd2D();
    glFlush(0);
    swiWaitForVBlank();
    return 1;
}
```

The whole file: [nds.c](../../samples/ConsoleGame/native/nds.c)

</details>

<details>
<summary>Nintendo 3DS: citro2d</summary>

The upper screen has 400x240 pixels. The memory of the graphics chip comes from `ConsoleLinearHeapSize`: the sample sets it to 4 MB.

```xml
<LinkerArg Include="-lcitro2d -lcitro3d" />
```

```c
#include <citro2d.h>

#define COLOR(c) C2D_Color32((c) >> 16 & 255, (c) >> 8 & 255, (c) & 255, 255)

static C3D_RenderTarget *target;

void screen_open(void)
{
    gfxInitDefault();
    C3D_Init(C3D_DEFAULT_CMDBUF_SIZE);
    C2D_Init(256);
    C2D_Prepare();
    target = C2D_CreateScreenTarget(GFX_TOP, GFX_LEFT);
}

void screen_clear(uint32_t c)
{
    C3D_FrameBegin(C3D_FRAME_SYNCDRAW);
    C2D_TargetClear(target, COLOR(c));
    C2D_SceneBegin(target);
}

void screen_fill(int x, int y, int width, int height, uint32_t c)
{
    C2D_DrawRectSolid(x, y, 0, width, height, COLOR(c));
}

int screen_show(void)
{
    C3D_FrameEnd(0);
    return aptMainLoop();
}
```

The whole file: [3ds.c](../../samples/ConsoleGame/native/3ds.c)

</details>

<details>
<summary>GameCube and Wii: GX</summary>

GX is in libogc, which is always linked. It needs about 40 lines to set up the display and the format of the corners, which are in the sample. The Wii Remote needs `-lwiiuse -lbte`.

```c
#include <gccore.h>

static void corner(int x, int y, uint32_t c)
{
    GX_Position2s16(x, y);
    GX_Color4u8(c >> 16, c >> 8, c, 255);
    GX_TexCoord2u8(0, 0);
}

void screen_fill(int x, int y, int width, int height, uint32_t c)
{
    GX_SetTevOp(GX_TEVSTAGE0, GX_PASSCLR);
    GX_Begin(GX_QUADS, GX_VTXFMT0, 4);
    corner(x, y, c);
    corner(x + width, y, c);
    corner(x + width, y + height, c);
    corner(x, y + height, c);
    GX_End();
}

void screen_clear(uint32_t c)
{
    screen_fill(0, 0, mode->fbWidth, mode->efbHeight, c);
}

int screen_show(void)
{
    GX_DrawDone();
    GX_CopyDisp(framebuffers[next], GX_TRUE);
    GX_DrawDone();
    VIDEO_SetNextFramebuffer(framebuffers[next]);
    VIDEO_Flush();
    VIDEO_WaitVSync();
    next ^= 1;
    return 1;
}
```

The whole file: [gamecube-wii.c](../../samples/ConsoleGame/native/gamecube-wii.c)

</details>

<details>
<summary>Wii U: SDL2</summary>

GX2 itself needs compiled shaders, even for a rectangle. SDL2 has them. All calls have to come from the thread that runs C#, on CPU 1.

```xml
<LinkerArg Include="-lSDL2" />
```

```c
#define SDL_MAIN_HANDLED
#include <SDL2/SDL.h>

static SDL_Renderer *renderer;

void screen_open(void)
{
    SDL_SetMainReady();
    SDL_Init(SDL_INIT_VIDEO);
    SDL_Window *window = SDL_CreateWindow("Game", 0, 0, 1280, 720, 0);
    renderer = SDL_CreateRenderer(window, -1, SDL_RENDERER_ACCELERATED | SDL_RENDERER_PRESENTVSYNC);
}

void screen_clear(uint32_t c)
{
    SDL_SetRenderDrawColor(renderer, c >> 16, c >> 8, c, 255);
    SDL_RenderClear(renderer);
}

void screen_fill(int x, int y, int width, int height, uint32_t c)
{
    SDL_Rect area = { x, y, width, height };
    SDL_SetRenderDrawColor(renderer, c >> 16, c >> 8, c, 255);
    SDL_RenderFillRect(renderer, &area);
}

int screen_show(void)
{
    SDL_RenderPresent(renderer);
    SDL_Event event;
    while (SDL_PollEvent(&event))
    {
        if (event.type == SDL_QUIT)
            return 0;
    }
    return 1;
}
```

The whole file: [wiiu.c](../../samples/ConsoleGame/native/wiiu.c)

</details>

<details>
<summary>PSP: sceGu</summary>

The screen has 480x272 pixels. **Use only libraries of the runtime package**, which has those of pspsdk. The ones that pspdev installs, such as its SDL2, have another calling convention than the code of the compiler: they may link, but numbers arrive in the wrong registers. Build other libraries from their source with `psp-o32-clang`.

```xml
<LinkerArg Include="-lpspgu -lpspge -lpspdisplay" />
```

```c
#include <pspdisplay.h>
#include <pspgu.h>

#define COLOR(c) (0xff000000 | ((c) & 255) << 16 | ((c) & 0xff00) | ((c) >> 16 & 255))

static unsigned int commands[16 * 1024] __attribute__((aligned(64)));
struct corner { unsigned int color; short x, y, z; };

void screen_clear(uint32_t c)
{
    sceGuStart(GU_DIRECT, commands);
    sceGuClearColor(COLOR(c));
    sceGuClear(GU_COLOR_BUFFER_BIT);
}

void screen_fill(int x, int y, int width, int height, uint32_t c)
{
    struct corner *corners = sceGuGetMemory(2 * sizeof(struct corner));
    corners[0] = (struct corner){ COLOR(c), x, y, 0 };
    corners[1] = (struct corner){ COLOR(c), x + width, y + height, 0 };
    sceGuDrawArray(GU_SPRITES, GU_COLOR_8888 | GU_VERTEX_16BIT | GU_TRANSFORM_2D, 2, NULL, corners);
}

int screen_show(void)
{
    sceGuFinish();
    sceGuSync(GU_SYNC_FINISH, GU_SYNC_WHAT_DONE);
    sceDisplayWaitVblankStart();
    sceGuSwapBuffers();
    return 1;
}
```

The whole file: [psp.c](../../samples/ConsoleGame/native/psp.c)

</details>

<details>
<summary>PS Vita: vita2d</summary>

The screen has 960x544 pixels. vita2d has the shaders that SceGxm needs.

```xml
<LinkerArg Include="-lvita2d -lSceGxm_stub -lSceDisplay_stub -lSceCtrl_stub -lSceSysmodule_stub -lSceCommonDialog_stub -lSceAppMgr_stub" />
```

```c
#include <vita2d.h>

#define COLOR(c) RGBA8((c) >> 16, (c) >> 8, (c), 255)

void screen_open(void)
{
    vita2d_init();
}

void screen_clear(uint32_t c)
{
    vita2d_start_drawing();
    vita2d_set_clear_color(COLOR(c));
    vita2d_clear_screen();
}

void screen_fill(int x, int y, int width, int height, uint32_t c)
{
    vita2d_draw_rectangle(x, y, width, height, COLOR(c));
}

int screen_show(void)
{
    vita2d_end_drawing();
    vita2d_swap_buffers();
    return 1;
}
```

The whole file: [vita.c](../../samples/ConsoleGame/native/vita.c)

</details>

## What doesn't work

- No sockets and `HttpClient`, except on the [3DS](#nintendo-3ds), the [Wii U](#wii-u) and [Windows CE](#windows-ce). No compression, no culture data.
- Files: reading and writing works on the devices that the host has mounted. Listing, creating and deleting folders doesn't.
- `RandomNumberGenerator` and `Guid.NewGuid` throw on the GameCube, Wii, Wii U and Switch, which have no secure random source. Use `Random`.
- `Marshal.GetFunctionPointerForDelegate` throws, except for a small number of delegates on the 3DS. Use `[UnmanagedCallersOnly]` functions and their address.
- `System.Text.Json` needs a [source generator](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation), because reflection for it is off. `JsonSerializerIsReflectionEnabledByDefault` turns it on, for a larger program.
- Exceptions have no stack trace, because that data is left out. `StackTraceSupport` adds it, except on the DS, and `StackTraceLineNumberSupport` adds the line numbers.
- A crash in native code ends the program without a message.

## Problems

| What you see | What to do |
| --- | --- |
| `NAOTLLVM021` | The toolchain is not where the environment variable in the message says. |
| `NAOTLLVM033` | An app for Windows CE needs clang, lld and llvm-objcopy. Install LLVM, and set `LLVM_BIN` to the directory of its programs if they are somewhere else. |
| `NAOTLLVM034` | Windows CE only accepts `vfp2` for `IlcInstructionSet`. Remove the setting for an app that runs on all supported processors. |
| `NU1101` for `GerardSmit.NativeAOT.LLVM.Runtime.<console>` | Nightly builds have no packages for the consoles. Use a release. |
| `undefined reference to SystemNative_...` | Your code, or a library, uses a part of .NET that the consoles don't have. |
| `undefined reference to` a function of yours | The `EntryPoint` of the C# function has another name, or the C file is not a `NativeSource` item. |
| `NAOTLLVM024` | A project with `OutputType` `Library`, or with `ConsoleDefaultHost` `false`, needs a C file with `main`. |
| `region ... overflowed` on the DS | The program is too large. See the [size options](../workflow/building/coreclr/nativeaot-llvm-nds.md#comparing-size-profiles). |
| `GC heap initialization failed` | The memory of the runtime is too small: raise `ConsoleMemorySize`. |

## Building the console SDK yourself

You only need this to change the runtime. See [Embedded platforms](../workflow/building/coreclr/nativeaot-llvm-embedded.md), which also explains how the parts fit together.
