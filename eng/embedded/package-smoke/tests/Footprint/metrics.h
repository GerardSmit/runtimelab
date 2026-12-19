// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The bottom screen uses RGB565 in the 3DS package host.
int footprint_pixel(int x, int y)
{
    u16* pixels = (u16*)gfxGetFramebuffer(GFX_BOTTOM, GFX_LEFT, NULL, NULL);
    pixels[x * 240 + 239 - y] = (u16)(x ^ y);
    return x + y;
}

#ifdef FOOTPRINT_METRICS
#include <malloc.h>
#include <stdint.h>

extern void EmbeddedGetWindowCommitValues(uint64_t* limit, uint64_t* used);
extern void EmbeddedPlatformGetCommitValues(uint64_t* limit, uint64_t* used);
extern void __real_RhpGcPoll(void* frame);
// The first argument to LLVM runtime helpers is the current shadow stack.
extern void* RhpGetCurrentThreadShadowStackBottom(void* frame);
extern void RhGetCurrentThreadStackBounds(void* frame, void** low, void** high);

static __thread int measureThread;
static unsigned nativePeak, shadowPeak, mallocPeak, windowPeak, processPeak;
static unsigned startup, remaining;
static int samples[8];

// Sample the main thread at existing out-of-line polls. Never touch stack
// contents or allocate here. The original poll must always execute.
void __wrap_RhpGcPoll(void* frame)
{
    if (measureThread)
    {
        void *low, *high;
        RhGetCurrentThreadStackBounds(frame, &low, &high);
        uintptr_t sp = (uintptr_t)__builtin_frame_address(0);
        uintptr_t bottom = (uintptr_t)RhpGetCurrentThreadShadowStackBottom(frame);
        if (sp >= (uintptr_t)low && sp <= (uintptr_t)high && (uintptr_t)high - sp > nativePeak)
            nativePeak = (uintptr_t)high - sp;
        if (bottom && (uintptr_t)frame >= bottom && (uintptr_t)frame - bottom > shadowPeak)
            shadowPeak = (uintptr_t)frame - bottom;
    }
    __real_RhpGcPoll(frame);
}

static void footprint_report(int code, int value)
{
    uint64_t limit, used;
    EmbeddedGetWindowCommitValues(&limit, &used);
    if (used > windowPeak) windowPeak = used;
    EmbeddedPlatformGetCommitValues(&limit, &used);
    if (used > processPeak) processPeak = used;
    remaining = limit >= used ? limit - used : 0;
    struct mallinfo info = mallinfo();
    if (info.uordblks > mallocPeak) mallocPeak = info.uordblks;
    if (code == -2)
    {
        measureThread = 1;
        startup = used;
        return;
    }
    if (code >= 10 && code <= 17)
    {
        samples[code - 10] = value;
        return;
    }
    measureThread = 0;
    FILE* file = fopen("sdmc:/footprint.csv", "w");
    if (file)
    {
        fputs("result,startup_commit,peak_commit,remaining,peak_window,peak_malloc,native_stack,shadow_stack,"
              "initial_heap,elapsed_ms,allocated,pause_us,gen0,gen1,gen2,live\n", file);
        fprintf(file, "%d,%u,%u,%u,%u,%u,%u,%u", code, startup, processPeak, remaining,
                windowPeak, mallocPeak, nativePeak, shadowPeak);
        for (int i = 0; i < 8; ++i) fprintf(file, ",%d", samples[i]);
        fputc('\n', file);
        fclose(file);
    }
}
#endif
