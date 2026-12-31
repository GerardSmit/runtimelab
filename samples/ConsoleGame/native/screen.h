// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The functions that Screen.Console.cs calls. Each console has them in its own C file. Colors are 0xAARRGGBB.

#pragma once
#include <stdint.h>

#define SPRITE_SIZE 16

enum
{
    BUTTON_LEFT = 1,
    BUTTON_RIGHT = 2,
};

#define RED(color) (((color) >> 16) & 0xff)
#define GREEN(color) (((color) >> 8) & 0xff)
#define BLUE(color) ((color) & 0xff)
#define ALPHA(color) ((color) >> 24)

void screen_open(void);
int screen_width(void);
int screen_height(void);

// Copies a picture of SPRITE_SIZE x SPRITE_SIZE pixels to the graphics chip.
void screen_set_sprite(const uint32_t *pixels);

// Starts a frame.
void screen_clear(uint32_t color);
void screen_fill(int x, int y, int width, int height, uint32_t color);
void screen_draw_sprite(int x, int y, int size);
// Ends the frame and waits until the display takes it. Returns 0 when the user leaves the game.
int screen_show(void);

// The buttons that are held.
int screen_buttons(void);
