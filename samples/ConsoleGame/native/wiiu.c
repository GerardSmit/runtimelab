// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Wii U: SDL2, which draws with GX2. GX2 itself needs compiled shaders, even for a rectangle.

#define SDL_MAIN_HANDLED
#include <SDL2/SDL.h>
#include <vpad/input.h>
#include "screen.h"

#define WIDTH 1280
#define HEIGHT 720

static SDL_Window *window;
static SDL_Renderer *renderer;
static SDL_Texture *texture;
static uint32_t held;

void screen_open(void)
{
    SDL_SetMainReady();
    SDL_Init(SDL_INIT_VIDEO);
    window = SDL_CreateWindow("Console game", 0, 0, WIDTH, HEIGHT, 0);
    renderer = SDL_CreateRenderer(window, -1, SDL_RENDERER_ACCELERATED | SDL_RENDERER_PRESENTVSYNC);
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
    texture = SDL_CreateTexture(renderer, SDL_PIXELFORMAT_ARGB8888, SDL_TEXTUREACCESS_STATIC, SPRITE_SIZE, SPRITE_SIZE);
    SDL_UpdateTexture(texture, NULL, pixels, SPRITE_SIZE * sizeof(*pixels));
    SDL_SetTextureBlendMode(texture, SDL_BLENDMODE_BLEND);
}

void screen_clear(uint32_t color)
{
    SDL_SetRenderDrawColor(renderer, RED(color), GREEN(color), BLUE(color), ALPHA(color));
    SDL_RenderClear(renderer);
}

void screen_fill(int x, int y, int width, int height, uint32_t color)
{
    SDL_Rect area = { x, y, width, height };
    SDL_SetRenderDrawColor(renderer, RED(color), GREEN(color), BLUE(color), ALPHA(color));
    SDL_RenderFillRect(renderer, &area);
}

void screen_draw_sprite(int x, int y, int size)
{
    SDL_Rect area = { x, y, size, size };
    SDL_RenderCopy(renderer, texture, NULL, &area);
}

int screen_show(void)
{
    SDL_RenderPresent(renderer);

    VPADStatus gamepad;
    VPADReadError error;
    if (VPADRead(VPAD_CHAN_0, &gamepad, 1, &error) > 0 && error == VPAD_READ_SUCCESS)
        held = gamepad.hold;

    // The HOME menu ends the game.
    SDL_Event event;
    while (SDL_PollEvent(&event))
    {
        if (event.type == SDL_QUIT)
        {
            SDL_DestroyTexture(texture);
            SDL_DestroyRenderer(renderer);
            SDL_DestroyWindow(window);
            SDL_Quit();
            return 0;
        }
    }
    return 1;
}

int screen_buttons(void)
{
    return (held & (VPAD_BUTTON_LEFT | VPAD_STICK_L_EMULATION_LEFT) ? BUTTON_LEFT : 0) |
        (held & (VPAD_BUTTON_RIGHT | VPAD_STICK_L_EMULATION_RIGHT) ? BUTTON_RIGHT : 0);
}
