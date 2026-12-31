// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if CONSOLE
using System.Runtime.InteropServices;

// The functions of native/screen.h, which each console has in its own C file.
internal static unsafe partial class Screen
{
    public static int Width => ScreenWidth();
    public static int Height => ScreenHeight();
    public static Buttons Buttons => (Buttons)ScreenButtons();

    public static void SetSprite(uint[] pixels)
    {
        // The C function copies the pixels, so the array only has to stay in its place during the call.
        fixed (uint* first = pixels)
            ScreenSetSprite(first);
    }

    [DllImport("__Internal", EntryPoint = "screen_open")]
    public static extern void Open();

    [DllImport("__Internal", EntryPoint = "screen_clear")]
    public static extern void Clear(uint color);

    [DllImport("__Internal", EntryPoint = "screen_fill")]
    public static extern void Fill(int x, int y, int width, int height, uint color);

    [DllImport("__Internal", EntryPoint = "screen_draw_sprite")]
    public static extern void DrawSprite(int x, int y, int size);

    public static bool Show() => ScreenShow() != 0;

    [DllImport("__Internal", EntryPoint = "screen_width")]
    private static extern int ScreenWidth();

    [DllImport("__Internal", EntryPoint = "screen_height")]
    private static extern int ScreenHeight();

    [DllImport("__Internal", EntryPoint = "screen_buttons")]
    private static extern int ScreenButtons();

    [DllImport("__Internal", EntryPoint = "screen_set_sprite")]
    private static extern void ScreenSetSprite(uint* pixels);

    [DllImport("__Internal", EntryPoint = "screen_show")]
    private static extern int ScreenShow();
}
#endif
