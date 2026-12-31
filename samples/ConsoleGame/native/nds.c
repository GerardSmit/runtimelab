// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Nintendo DS: gl2d of libnds, which draws in 2D with the 3D chip.

#include <nds.h>
#include <gl2d.h>
#include "screen.h"

unsigned int __stacksize__ = NATIVEAOT_STACK_SIZE;

// The chip has 5 bits for each color.
#define COLOR(color) RGB15(RED(color) >> 3, GREEN(color) >> 3, BLUE(color) >> 3)

static glImage sprite[1];

void screen_open(void)
{
    // The clock of the runtime.
    tickInit();
    videoSetMode(MODE_0_3D);
    vramSetBankA(VRAM_A_TEXTURE);
    glScreen2D();
    // The lower screen is not used. Without a mode, it is white.
    videoSetModeSub(MODE_0_2D);
    setBackdropColorSub(RGB15(0, 0, 0));
}

int screen_width(void)
{
    return SCREEN_WIDTH;
}

int screen_height(void)
{
    return SCREEN_HEIGHT;
}

void screen_set_sprite(const uint32_t *pixels)
{
    // Not on the stack: it is in memory that the copy to the video memory can't read.
    static u16 texture[SPRITE_SIZE * SPRITE_SIZE] __attribute__((aligned(32)));
    for (int i = 0; i < SPRITE_SIZE * SPRITE_SIZE; i++)
        texture[i] = COLOR(pixels[i]) | (ALPHA(pixels[i]) ? BIT(15) : 0);
    DC_FlushRange(texture, sizeof(texture));
    glLoadTileSet(sprite, SPRITE_SIZE, SPRITE_SIZE, SPRITE_SIZE, SPRITE_SIZE, GL_RGBA, TEXTURE_SIZE_16, TEXTURE_SIZE_16,
        TEXGEN_OFF, 0, NULL, (const u8 *)texture);
}

void screen_clear(uint32_t color)
{
    glClearColor(RED(color) >> 3, GREEN(color) >> 3, BLUE(color) >> 3, 31);
    glBegin2D();
}

void screen_fill(int x, int y, int width, int height, uint32_t color)
{
    glBoxFilled(x, y, x + width - 1, y + height - 1, COLOR(color));
}

void screen_draw_sprite(int x, int y, int size)
{
    // The color of the last box would tint the sprite.
    glColor(RGB15(31, 31, 31));
    // A scale of 1 << 12 is the size of the picture.
    glSpriteScale(x, y, (size << 12) / SPRITE_SIZE, GL_FLIP_NONE, sprite);
}

int screen_show(void)
{
    glEnd2D();
    glFlush(0);
    swiWaitForVBlank();
    scanKeys();
    return !(keysHeld() & KEY_START);
}

int screen_buttons(void)
{
    int keys = keysHeld();
    return (keys & KEY_LEFT ? BUTTON_LEFT : 0) | (keys & KEY_RIGHT ? BUTTON_RIGHT : 0);
}
