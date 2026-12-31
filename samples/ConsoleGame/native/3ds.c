// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Nintendo 3DS: citro2d, on the upper screen.

#include <citro2d.h>
#include "screen.h"

unsigned int __stacksize__ = NATIVEAOT_STACK_SIZE;
u32 __ctru_heap_size = NATIVEAOT_HEAP_SIZE;
u32 __ctru_linear_heap_size = NATIVEAOT_LINEAR_HEAP_SIZE;

#define COLOR(color) C2D_Color32(RED(color), GREEN(color), BLUE(color), ALPHA(color))

static C3D_RenderTarget *target;
static C3D_Tex texture;
// The first pixel is at the upper left, where the vertical coordinate of a texture is 1.
static const Tex3DS_SubTexture whole = { SPRITE_SIZE, SPRITE_SIZE, 0.0f, 1.0f, 1.0f, 0.0f };

void screen_open(void)
{
    gfxInitDefault();
    C3D_Init(C3D_DEFAULT_CMDBUF_SIZE);
    // The number of rectangles and sprites in a frame.
    C2D_Init(256);
    C2D_Prepare();
    target = C2D_CreateScreenTarget(GFX_TOP, GFX_LEFT);
}

int screen_width(void)
{
    return GSP_SCREEN_HEIGHT_TOP;
}

int screen_height(void)
{
    return GSP_SCREEN_WIDTH;
}

void screen_set_sprite(const uint32_t *pixels)
{
    C3D_TexInit(&texture, SPRITE_SIZE, SPRITE_SIZE, GPU_RGBA8);
    u32 *data = texture.data;
    for (int y = 0; y < SPRITE_SIZE; y++)
    {
        for (int x = 0; x < SPRITE_SIZE; x++)
        {
            // A texture is made of tiles of 8x8 pixels. In a tile, the bits of x and y alternate.
            int index = (y / 8 * (SPRITE_SIZE / 8) + x / 8) * 64;
            for (int bit = 0; bit < 3; bit++)
                index |= ((x >> bit) & 1) << (2 * bit) | ((y >> bit) & 1) << (2 * bit + 1);
            uint32_t pixel = pixels[y * SPRITE_SIZE + x];
            data[index] = pixel << 8 | pixel >> 24;
        }
    }
    C3D_TexFlush(&texture);
}

void screen_clear(uint32_t color)
{
    C3D_FrameBegin(C3D_FRAME_SYNCDRAW);
    C2D_TargetClear(target, COLOR(color));
    C2D_SceneBegin(target);
}

void screen_fill(int x, int y, int width, int height, uint32_t color)
{
    C2D_DrawRectSolid(x, y, 0, width, height, COLOR(color));
}

void screen_draw_sprite(int x, int y, int size)
{
    C2D_Image image = { &texture, &whole };
    C2D_DrawImageAt(image, x, y, 0, NULL, (float)size / SPRITE_SIZE, (float)size / SPRITE_SIZE);
}

int screen_show(void)
{
    C3D_FrameEnd(0);
    hidScanInput();
    if (aptMainLoop() && !(hidKeysHeld() & KEY_START))
        return 1;
    C2D_Fini();
    C3D_Fini();
    gfxExit();
    return 0;
}

int screen_buttons(void)
{
    // KEY_LEFT and KEY_RIGHT are the buttons as well as the circle pad.
    u32 keys = hidKeysHeld();
    return (keys & KEY_LEFT ? BUTTON_LEFT : 0) | (keys & KEY_RIGHT ? BUTTON_RIGHT : 0);
}
