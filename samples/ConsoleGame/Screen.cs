// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// What the game draws with. Colors are 0xAARRGGBB. Screen.Console.cs has the consoles, Screen.Text.cs the PC.
internal static partial class Screen
{
    // The width and height of the picture of the sprite in pixels. DrawSprite can draw it in any size.
    public const int SpriteSize = 16;
}

// The values of native/screen.h.
[Flags]
internal enum Buttons
{
    None = 0,
    Left = 1,
    Right = 2,
}
