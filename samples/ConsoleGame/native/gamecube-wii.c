// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// GameCube and Wii: GX, the library of the graphics chip in libogc.

#include <gccore.h>
#include <malloc.h>
#include <string.h>
#if defined(HW_RVL)
#include <wiiuse/wpad.h>
#endif
#include "screen.h"

#define FIFO_SIZE (256 * 1024)

static GXRModeObj *mode;
// The chip draws in its own memory and copies the frame to one of these, while the display shows the other.
static void *framebuffers[2];
static int next;
static GXTexObj texture;

void screen_open(void)
{
    VIDEO_Init();
    PAD_Init();
#if defined(HW_RVL)
    WPAD_Init();
#endif
    mode = VIDEO_GetPreferredMode(NULL);
    framebuffers[0] = MEM_K0_TO_K1(SYS_AllocateFramebuffer(mode));
    framebuffers[1] = MEM_K0_TO_K1(SYS_AllocateFramebuffer(mode));
    VIDEO_Configure(mode);
    VIDEO_SetNextFramebuffer(framebuffers[0]);
    VIDEO_SetBlack(false);
    VIDEO_Flush();
    VIDEO_WaitVSync();

    // The commands for the chip go through this buffer.
    void *fifo = memalign(32, FIFO_SIZE);
    memset(fifo, 0, FIFO_SIZE);
    GX_Init(fifo, FIFO_SIZE);

    // The size of the frame, and how it is copied to the display.
    GX_SetViewport(0, 0, mode->fbWidth, mode->efbHeight, 0, 1);
    GX_SetScissor(0, 0, mode->fbWidth, mode->efbHeight);
    GX_SetDispCopySrc(0, 0, mode->fbWidth, mode->efbHeight);
    GX_SetDispCopyDst(mode->fbWidth, GX_SetDispCopyYScale(GX_GetYScaleFactor(mode->efbHeight, mode->xfbHeight)));
    GX_SetCopyFilter(mode->aa, mode->sample_pattern, GX_TRUE, mode->vfilter);
    GX_SetFieldMode(mode->field_rendering, mode->viHeight == 2 * mode->xfbHeight ? GX_ENABLE : GX_DISABLE);

    // One unit is one pixel, and the upper left corner is 0, 0.
    Mtx44 projection;
    guOrtho(projection, 0, mode->efbHeight, 0, mode->fbWidth, 0, 2);
    GX_LoadProjectionMtx(projection, GX_ORTHOGRAPHIC);
    Mtx view;
    guMtxTrans(view, 0, 0, -1);
    GX_LoadPosMtxImm(view, GX_PNMTX0);

    // A corner has a position, a color and a place in the texture.
    GX_ClearVtxDesc();
    GX_SetVtxDesc(GX_VA_POS, GX_DIRECT);
    GX_SetVtxDesc(GX_VA_CLR0, GX_DIRECT);
    GX_SetVtxDesc(GX_VA_TEX0, GX_DIRECT);
    GX_SetVtxAttrFmt(GX_VTXFMT0, GX_VA_POS, GX_POS_XY, GX_S16, 0);
    GX_SetVtxAttrFmt(GX_VTXFMT0, GX_VA_CLR0, GX_CLR_RGBA, GX_RGBA8, 0);
    GX_SetVtxAttrFmt(GX_VTXFMT0, GX_VA_TEX0, GX_TEX_ST, GX_U8, 0);
    GX_SetNumChans(1);
    GX_SetNumTexGens(1);
    GX_SetTexCoordGen(GX_TEXCOORD0, GX_TG_MTX2x4, GX_TG_TEX0, GX_IDENTITY);
    GX_SetTevOrder(GX_TEVSTAGE0, GX_TEXCOORD0, GX_TEXMAP0, GX_COLOR0A0);

    // No depth, and transparent pixels.
    GX_SetCullMode(GX_CULL_NONE);
    GX_SetZMode(GX_FALSE, GX_ALWAYS, GX_FALSE);
    GX_SetBlendMode(GX_BM_BLEND, GX_BL_SRCALPHA, GX_BL_INVSRCALPHA, GX_LO_CLEAR);
}

int screen_width(void)
{
    return mode->fbWidth;
}

int screen_height(void)
{
    return mode->efbHeight;
}

void screen_set_sprite(const uint32_t *pixels)
{
    // A texture is made of tiles of 4x4 pixels. A pixel has 5 bits for each color, or none at all.
    static u16 data[SPRITE_SIZE * SPRITE_SIZE] __attribute__((aligned(32)));
    u16 *next_pixel = data;
    for (int tile = 0; tile < SPRITE_SIZE * SPRITE_SIZE / 16; tile++)
    {
        const uint32_t *corner = pixels + tile / (SPRITE_SIZE / 4) * 4 * SPRITE_SIZE + tile % (SPRITE_SIZE / 4) * 4;
        for (int i = 0; i < 16; i++)
        {
            uint32_t pixel = corner[i / 4 * SPRITE_SIZE + i % 4];
            *next_pixel++ = ALPHA(pixel) ? 0x8000 | RED(pixel) >> 3 << 10 | GREEN(pixel) >> 3 << 5 | BLUE(pixel) >> 3 : 0;
        }
    }
    DCFlushRange(data, sizeof(data));
    GX_InitTexObj(&texture, data, SPRITE_SIZE, SPRITE_SIZE, GX_TF_RGB5A3, GX_CLAMP, GX_CLAMP, GX_FALSE);
    GX_InitTexObjLOD(&texture, GX_NEAR, GX_NEAR, 0, 0, 0, GX_FALSE, GX_FALSE, GX_ANISO_1);
    GX_InvalidateTexAll();
    GX_LoadTexObj(&texture, GX_TEXMAP0);
}

static void corner(int x, int y, uint32_t color, int s, int t)
{
    GX_Position2s16(x, y);
    GX_Color4u8(RED(color), GREEN(color), BLUE(color), ALPHA(color));
    GX_TexCoord2u8(s, t);
}

static void draw(int x, int y, int width, int height, uint32_t color)
{
    GX_Begin(GX_QUADS, GX_VTXFMT0, 4);
    corner(x, y, color, 0, 0);
    corner(x + width, y, color, 1, 0);
    corner(x + width, y + height, color, 1, 1);
    corner(x, y + height, color, 0, 1);
    GX_End();
}

void screen_clear(uint32_t color)
{
    screen_fill(0, 0, mode->fbWidth, mode->efbHeight, color);
}

void screen_fill(int x, int y, int width, int height, uint32_t color)
{
    GX_SetTevOp(GX_TEVSTAGE0, GX_PASSCLR);
    draw(x, y, width, height, color);
}

void screen_draw_sprite(int x, int y, int size)
{
    GX_SetTevOp(GX_TEVSTAGE0, GX_REPLACE);
    draw(x, y, size, size, 0xffffffff);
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

    PAD_ScanPads();
#if defined(HW_RVL)
    WPAD_ScanPads();
    if (WPAD_ButtonsHeld(0) & WPAD_BUTTON_HOME)
        return 0;
#endif
    return !(PAD_ButtonsHeld(0) & PAD_BUTTON_START) && !SYS_ResetButtonDown();
}

int screen_buttons(void)
{
    int pad = PAD_ButtonsHeld(0);
    int stick = PAD_StickX(0);
    bool left = pad & PAD_BUTTON_LEFT || stick < -30;
    bool right = pad & PAD_BUTTON_RIGHT || stick > 30;
#if defined(HW_RVL)
    int remote = WPAD_ButtonsHeld(0);
    left |= (remote & WPAD_BUTTON_LEFT) != 0;
    right |= (remote & WPAD_BUTTON_RIGHT) != 0;
#endif
    return (left ? BUTTON_LEFT : 0) | (right ? BUTTON_RIGHT : 0);
}
