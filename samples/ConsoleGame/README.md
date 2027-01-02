# Console game

A paddle and a ball for the Nintendo DS, 3DS, GameCube, Wii, Wii U, PSP, PS Vita and Windows CE. The game itself is one C# file that all consoles share. Each console draws with its graphics chip, through the library that is usual for it.

Copy this folder to a place outside the repository, whose settings would apply otherwise. Install the toolchain of your console, see [Making an app for a console](../../docs/using-nativeaot/consoles.md), and publish:

```
dotnet publish -r nds
```

The other names are `3ds`, `gamecube`, `wii`, `wiiu`, `psp`, `vita` and `wince`. `dotnet run` shows the game as text in a terminal on the PC.

| File | What it has |
| --- | --- |
| `Program.cs` | The game |
| `Screen.cs`, `Screen.Console.cs` | The functions to draw with, and how they call C |
| `Screen.Text.cs` | The same functions for the PC |
| `native/screen.h` | The C side of these functions |
| `native/<console>.c` | The functions for one console |

The project is a `WinExe`, so the SDK starts `Main` without opening a text console, and the game draws on the screen itself.

The left and right buttons move the paddle. Start ends the game, except on the Wii (HOME on the remote, or Reset), and the Wii U and PSP (the HOME menu). On Windows CE, OK in the title bar ends it.

CI publishes the game for every console, and checks its picture in an emulator of the DS, 3DS, GameCube, Wii, PSP and Windows CE. It has also run on a Pocket PC, an ASUS MyPal A620. On the Wii U and PS Vita it has only been built, not run.
