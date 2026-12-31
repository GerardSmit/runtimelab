// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// PSP: sceGu, the library of the graphics chip in pspsdk. The one in PSP_O32 is linked, not the one of pspdev, which has
// another calling convention.

#include <pspctrl.h>
#include <pspdisplay.h>
#include <pspgu.h>
#include <pspkernel.h>
#include <string.h>
#include "screen.h"

PSP_MODULE_INFO("ConsoleGame", 0, 1, 0);
PSP_MAIN_THREAD_ATTR(PSP_THREAD_ATTR_USER | PSP_THREAD_ATTR_VFPU);
PSP_MAIN_THREAD_STACK_SIZE_KB(NATIVEAOT_STACK_SIZE / 1024);
PSP_HEAP_SIZE_KB(NATIVEAOT_HEAP_SIZE / 1024);

#define WIDTH 480
#define HEIGHT 272
// The length of a line in memory, which has to be a power of two.
#define LINE 512
#define FRAME_BYTES (LINE * HEIGHT * 4)

// The colors of the chip are 0xAABBGGRR.
#define COLOR(color) (ALPHA(color) << 24 | BLUE(color) << 16 | GREEN(color) << 8 | RED(color))

struct corner
{
    u16 s, t;
    u32 color;
    s16 x, y, z;
};

// The commands for the chip in a frame.
static u32 commands[16 * 1024] __attribute__((aligned(64)));
static u32 texture[SPRITE_SIZE * SPRITE_SIZE] __attribute__((aligned(64)));
static volatile int ended;

static int on_exit_game(int first, int second, void *common)
{
    ended = 1;
    return 0;
}

// The HOME menu calls a function of the game to end it, on a thread that only waits for that.
static int wait_for_exit(SceSize size, void *data)
{
    sceKernelRegisterExitCallback(sceKernelCreateCallback("exit", on_exit_game, NULL));
    sceKernelSleepThreadCB();
    return 0;
}

void screen_open(void)
{
    int thread = sceKernelCreateThread("exit", wait_for_exit, 0x11, 4096, 0, NULL);
    if (thread >= 0)
        sceKernelStartThread(thread, 0, NULL);
    sceCtrlSetSamplingMode(PSP_CTRL_MODE_ANALOG);

    // Two frames in the video memory: the one that is drawn and the one that is shown.
    sceGuInit();
    sceGuStart(GU_DIRECT, commands);
    sceGuDrawBuffer(GU_PSM_8888, (void *)0, LINE);
    sceGuDispBuffer(WIDTH, HEIGHT, (void *)FRAME_BYTES, LINE);
    // The middle of the coordinates of the chip is the middle of the screen.
    sceGuOffset(2048 - WIDTH / 2, 2048 - HEIGHT / 2);
    sceGuViewport(2048, 2048, WIDTH, HEIGHT);
    sceGuScissor(0, 0, WIDTH, HEIGHT);
    sceGuEnable(GU_SCISSOR_TEST);
    sceGuDisable(GU_DEPTH_TEST);
    sceGuEnable(GU_BLEND);
    sceGuBlendFunc(GU_ADD, GU_SRC_ALPHA, GU_ONE_MINUS_SRC_ALPHA, 0, 0);
    sceGuFinish();
    sceGuSync(GU_SYNC_FINISH, GU_SYNC_WHAT_DONE);
    sceDisplayWaitVblankStart();
    sceGuDisplay(GU_TRUE);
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
    for (int i = 0; i < SPRITE_SIZE * SPRITE_SIZE; i++)
        texture[i] = COLOR(pixels[i]);
    sceKernelDcacheWritebackRange(texture, sizeof(texture));
}

void screen_clear(uint32_t color)
{
    sceGuStart(GU_DIRECT, commands);
    sceGuClearColor(COLOR(color));
    sceGuClear(GU_COLOR_BUFFER_BIT);
}

// A rectangle is two corners. They stay in the command list until the chip has drawn them.
static void draw(int x, int y, int width, int height, u32 color)
{
    struct corner *corners = sceGuGetMemory(2 * sizeof(struct corner));
    corners[0] = (struct corner){ 0, 0, color, x, y, 0 };
    corners[1] = (struct corner){ SPRITE_SIZE, SPRITE_SIZE, color, x + width, y + height, 0 };
    sceGuDrawArray(GU_SPRITES, GU_TEXTURE_16BIT | GU_COLOR_8888 | GU_VERTEX_16BIT | GU_TRANSFORM_2D, 2, NULL, corners);
}

void screen_fill(int x, int y, int width, int height, uint32_t color)
{
    sceGuDisable(GU_TEXTURE_2D);
    draw(x, y, width, height, COLOR(color));
}

void screen_draw_sprite(int x, int y, int size)
{
    sceGuEnable(GU_TEXTURE_2D);
    sceGuTexMode(GU_PSM_8888, 0, 0, 0);
    sceGuTexImage(0, SPRITE_SIZE, SPRITE_SIZE, SPRITE_SIZE, texture);
    sceGuTexFunc(GU_TFX_REPLACE, GU_TCC_RGBA);
    sceGuTexFilter(GU_NEAREST, GU_NEAREST);
    draw(x, y, size, size, 0xffffffff);
}

int screen_show(void)
{
    sceGuFinish();
    sceGuSync(GU_SYNC_FINISH, GU_SYNC_WHAT_DONE);
    sceDisplayWaitVblankStart();
    sceGuSwapBuffers();
    if (!ended)
        return 1;
    sceGuTerm();
    return 0;
}

int screen_buttons(void)
{
    SceCtrlData pad;
    sceCtrlPeekBufferPositive(&pad, 1);
    return (pad.Buttons & PSP_CTRL_LEFT || pad.Lx < 64 ? BUTTON_LEFT : 0) |
        (pad.Buttons & PSP_CTRL_RIGHT || pad.Lx > 192 ? BUTTON_RIGHT : 0);
}
