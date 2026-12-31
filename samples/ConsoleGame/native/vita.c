// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// PS Vita: vita2d, which draws with SceGxm and has the shaders for it.

#include <psp2/ctrl.h>
#include <vita2d.h>
#include "screen.h"

unsigned int sceUserMainThreadStackSize = NATIVEAOT_STACK_SIZE;
#if defined(NATIVEAOT_HEAP_SIZE)
unsigned int _newlib_heap_size_user = NATIVEAOT_HEAP_SIZE;
#endif

#define WIDTH 960
#define HEIGHT 544
#define COLOR(color) RGBA8(RED(color), GREEN(color), BLUE(color), ALPHA(color))

static vita2d_texture *texture;

void screen_open(void)
{
    sceCtrlSetSamplingMode(SCE_CTRL_MODE_ANALOG);
    vita2d_init();
}

int screen_width(void)
{
    return WIDTH;
}

int screen_height(void)
{
    return HEIGHT;
}

void screen_set_sprite(const uint32_t *pixels)
{
    texture = vita2d_create_empty_texture(SPRITE_SIZE, SPRITE_SIZE);
    uint32_t *data = vita2d_texture_get_datap(texture);
    int line = vita2d_texture_get_stride(texture) / sizeof(*data);
    for (int y = 0; y < SPRITE_SIZE; y++)
    {
        for (int x = 0; x < SPRITE_SIZE; x++)
            data[y * line + x] = COLOR(pixels[y * SPRITE_SIZE + x]);
    }
}

void screen_clear(uint32_t color)
{
    vita2d_start_drawing();
    vita2d_set_clear_color(COLOR(color));
    vita2d_clear_screen();
}

void screen_fill(int x, int y, int width, int height, uint32_t color)
{
    vita2d_draw_rectangle(x, y, width, height, COLOR(color));
}

void screen_draw_sprite(int x, int y, int size)
{
    float scale = (float)size / SPRITE_SIZE;
    vita2d_draw_texture_scale(texture, x, y, scale, scale);
}

int screen_show(void)
{
    vita2d_end_drawing();
    // Waits for the display.
    vita2d_swap_buffers();

    // Start ends the game.
    SceCtrlData pad;
    sceCtrlPeekBufferPositive(0, &pad, 1);
    return !(pad.buttons & SCE_CTRL_START);
}

int screen_buttons(void)
{
    SceCtrlData pad;
    sceCtrlPeekBufferPositive(0, &pad, 1);
    return (pad.buttons & SCE_CTRL_LEFT || pad.lx < 64 ? BUTTON_LEFT : 0) |
        (pad.buttons & SCE_CTRL_RIGHT || pad.lx > 192 ? BUTTON_RIGHT : 0);
}
