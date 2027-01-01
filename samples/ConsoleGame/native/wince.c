// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Windows CE (Pocket PC and Windows Mobile): a window of the whole screen and a picture in memory, which GDI copies to it.

#include "wince.h"
#include "screen.h"

#define WM_DESTROY 0x0002
#define WM_CLOSE 0x0010
#define WM_COMMAND 0x0111
#define VK_LEFT 0x25
#define VK_RIGHT 0x27
#define SRCCOPY 0x00cc0020

static HANDLE window, window_dc, picture_dc;
static ce_rect area;
static uint32_t *pixels;
static uint32_t sprite[SPRITE_SIZE * SPRITE_SIZE];
static int closed;

intptr_t wince_window_proc(HANDLE window, uint32_t message, uintptr_t w, intptr_t l)
{
    // "OK" in the title bar, or a request of the system.
    if (message == WM_CLOSE || message == WM_DESTROY || (message == WM_COMMAND && (w & 0xffff) == 1))
    {
        closed = 1;
        return 0;
    }
    return ce_DefWindowProcW(window, message, w, l);
}

void screen_open(void)
{
    static const WCHAR name[] = {'G', 'a', 'm', 'e', 0};
    HANDLE instance = ce_GetModuleHandleW(NULL);
    ce_windowclass window_class = { .procedure = wince_window_entry, .instance = instance, .name = name };
    ce_RegisterClassW(&window_class);
    // WS_EX_CAPTIONOKBTN, WS_VISIBLE and the default place and size (CW_USEDEFAULT).
    const int place = (int)0x80000000;
    window = ce_CreateWindowExW(0x80000000, name, name, 0x10000000, place, place, place, place, NULL, NULL, instance, NULL);
    ce_GetClientRect(window, &area);

    window_dc = ce_GetDC(window);
    picture_dc = ce_CreateCompatibleDC(window_dc);
    ce_bitmapinfo info = { .size = 40, .width = area.right, .height = -area.bottom, .planes = 1, .bits = 32 };
    void *memory = NULL;
    HANDLE picture = ce_CreateDIBSection(picture_dc, &info, 0, &memory, NULL, 0);
    ce_SelectObject(picture_dc, picture);
    pixels = memory;
}

int screen_width(void)
{
    return area.right;
}

int screen_height(void)
{
    return area.bottom;
}

void screen_set_sprite(const uint32_t *source)
{
    for (int i = 0; i < SPRITE_SIZE * SPRITE_SIZE; i++)
        sprite[i] = source[i];
}

void screen_clear(uint32_t color)
{
    screen_fill(0, 0, area.right, area.bottom, color);
}

static void set_pixel(int x, int y, uint32_t color)
{
    if (x >= 0 && y >= 0 && x < area.right && y < area.bottom)
        pixels[y * area.right + x] = color;
}

void screen_fill(int x, int y, int width, int height, uint32_t color)
{
    for (int row = y; row < y + height; row++)
    {
        for (int column = x; column < x + width; column++)
            set_pixel(column, row, color);
    }
}

void screen_draw_sprite(int x, int y, int size)
{
    for (int row = 0; row < size; row++)
    {
        for (int column = 0; column < size; column++)
        {
            uint32_t color = sprite[row * SPRITE_SIZE / size * SPRITE_SIZE + column * SPRITE_SIZE / size];
            if (ALPHA(color))
                set_pixel(x + column, y + row, color);
        }
    }
}

int screen_show(void)
{
    ce_BitBlt(window_dc, 0, 0, area.right, area.bottom, picture_dc, 0, 0, SRCCOPY);
    ce_message message;
    while (ce_PeekMessageW(&message, NULL, 0, 0, 1))
    {
        ce_TranslateMessage(&message);
        ce_DispatchMessageW(&message);
    }
    // The system has no call that waits for the display.
    static uint32_t last;
    uint32_t elapsed = ce_GetTickCount() - last;
    ce_Sleep(elapsed < 16 ? 16 - elapsed : 1);
    last = ce_GetTickCount();
    return !closed;
}

int screen_buttons(void)
{
    return (ce_GetAsyncKeyState(VK_LEFT) < 0 ? BUTTON_LEFT : 0) | (ce_GetAsyncKeyState(VK_RIGHT) < 0 ? BUTTON_RIGHT : 0);
}
