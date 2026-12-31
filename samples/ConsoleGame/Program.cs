// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The whole game. It is the same on every console and on the PC, and only draws through the functions of Screen.

const uint Background = 0xFF102040;
const uint PaddleColor = 0xFFF8C020;
const uint PointColor = 0xFF40E060;

Screen.Open();

// The consoles have screens of 192 to 720 lines, so all sizes are in units of 1/96 of the height.
int unit = Screen.Height / 96;
int width = Screen.Width / unit;
int height = Screen.Height / unit;

const int PaddleWidth = 24;
const int PaddleHeight = 4;
const int BallSize = 8;
const int MaxPoints = 10;

int paddleX = (width - PaddleWidth) / 2;
int paddleY = height - 10;
int ballX = width / 2, ballY = 20;
int speedX = 1, speedY = 1;
int points = 0;

Screen.SetSprite(CreateBall());

// Screen.Show waits for the display, so this loop runs once per frame, 60 times a second on the consoles.
do
{
    Buttons buttons = Screen.Buttons;
    if ((buttons & Buttons.Left) != 0)
        paddleX = Math.Max(paddleX - 2, 0);
    if ((buttons & Buttons.Right) != 0)
        paddleX = Math.Min(paddleX + 2, width - PaddleWidth);

    ballX += speedX;
    ballY += speedY;
    if (ballX <= 0 || ballX >= width - BallSize)
        speedX = -speedX;
    if (ballY <= 0)
        speedY = 1;

    bool overPaddle = ballX + BallSize > paddleX && ballX < paddleX + PaddleWidth;
    if (speedY > 0 && ballY + BallSize == paddleY && overPaddle)
    {
        speedY = -1;
        points = Math.Min(points + 1, MaxPoints);
    }
    else if (ballY > height)
    {
        ballY = 20;
        points = 0;
    }

    Screen.Clear(Background);
    for (int i = 0; i < points; i++)
        Fill(4 + i * 6, 4, 4, 4, PointColor);
    Fill(paddleX, paddleY, PaddleWidth, PaddleHeight, PaddleColor);
    Screen.DrawSprite(ballX * unit, ballY * unit, BallSize * unit);
}
while (Screen.Show());

void Fill(int x, int y, int w, int h, uint color) => Screen.Fill(x * unit, y * unit, w * unit, h * unit, color);

// Makes the picture of the ball, which a real game would load from a file: a red disc with a light spot.
static uint[] CreateBall()
{
    var pixels = new uint[Screen.SpriteSize * Screen.SpriteSize];
    for (int i = 0; i < pixels.Length; i++)
    {
        // The distances to the center, in half pixels.
        int x = i % Screen.SpriteSize * 2 + 1 - Screen.SpriteSize;
        int y = i / Screen.SpriteSize * 2 + 1 - Screen.SpriteSize;
        if (x * x + y * y > Screen.SpriteSize * Screen.SpriteSize)
            pixels[i] = 0; // Transparent
        else if ((x + 5) * (x + 5) + (y + 5) * (y + 5) < 16)
            pixels[i] = 0xFFF8F8F8;
        else
            pixels[i] = 0xFFE83028;
    }
    return pixels;
}
