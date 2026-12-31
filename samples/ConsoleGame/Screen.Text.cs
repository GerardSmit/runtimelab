// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if !CONSOLE
using System.Text;

// Draws the game with characters, so that "dotnet run" shows it in a terminal. The arrow keys move the paddle and Escape
// ends the game. Without a terminal, it prints a few frames.
internal static partial class Screen
{
    // A character is about twice as high as it is wide.
    private const int CharWidth = 2;
    private const int CharHeight = 4;

    private static readonly char[,] s_text = new char[Height / CharHeight, Width / CharWidth];
    private static readonly bool s_terminal = !Console.IsInputRedirected && !Console.IsOutputRedirected;
    private static int s_frame;
    private static int s_lastKeyFrame;
    private static bool s_end;
    private static Buttons s_buttons;

    public static int Width => 128;
    public static int Height => 96;

    public static Buttons Buttons
    {
        get
        {
            while (s_terminal && Console.KeyAvailable)
            {
                ConsoleKey key = Console.ReadKey(intercept: true).Key;
                s_end |= key == ConsoleKey.Escape;
                s_buttons = key switch
                {
                    ConsoleKey.LeftArrow => Buttons.Left,
                    ConsoleKey.RightArrow => Buttons.Right,
                    _ => Buttons.None,
                };
                s_lastKeyFrame = s_frame;
            }
            // A terminal repeats a key that is held but doesn't say when it is released.
            return s_frame - s_lastKeyFrame < 10 ? s_buttons : Buttons.None;
        }
    }

    public static void Open()
    {
        if (s_terminal)
            Console.Clear();
    }

    public static void SetSprite(uint[] pixels)
    {
    }

    public static void Clear(uint color) => Draw(0, 0, Width, Height, ' ');

    public static void Fill(int x, int y, int width, int height, uint color) => Draw(x, y, width, height, '#');

    public static void DrawSprite(int x, int y, int size) => Draw(x, y, size, size, 'O');

    public static bool Show()
    {
        var frame = new StringBuilder();
        for (int row = 0; row < s_text.GetLength(0); row++)
        {
            for (int column = 0; column < s_text.GetLength(1); column++)
                frame.Append(s_text[row, column]);
            frame.AppendLine();
        }

        if (s_terminal)
            Console.SetCursorPosition(0, 0);
        Console.Write(frame);
        Thread.Sleep(16);
        s_frame++;
        return !s_end && (s_terminal || s_frame < 3);
    }

    private static void Draw(int x, int y, int width, int height, char c)
    {
        for (int row = Math.Max(y, 0) / CharHeight; row < Math.Min(y + height, Height) / (double)CharHeight; row++)
        {
            for (int column = Math.Max(x, 0) / CharWidth; column < Math.Min(x + width, Width) / (double)CharWidth; column++)
                s_text[row, column] = c;
        }
    }
}
#endif
