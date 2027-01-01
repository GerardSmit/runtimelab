// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <stdio.h>
#if defined(DS)
#include <nds.h>
#include <sys/iosupport.h>
unsigned int __stacksize__ = 16 * 1024;
#if defined(NDS_WINDOW_KB)
unsigned int _nativeaot_memory_size = NDS_WINDOW_KB * 1024;
#elif defined(GAME_LOOP)
unsigned int _nativeaot_memory_size = GAME_WINDOW_KB * 1024;
#elif defined(CONCURRENCY)
unsigned int _nativeaot_memory_size = 1536 * 1024;
#elif defined(SMOKE_EXE)
unsigned int _nativeaot_memory_size = 1024 * 1024;
#else
unsigned int _nativeaot_memory_size = 960 * 1024;
#endif
#elif defined(CTR)
#include <3ds.h>
#include <sys/iosupport.h>
#if defined(GAME_LOOP)
unsigned int __stacksize__ = GAME_STACK_KB * 1024;
u32 __ctru_heap_size = GAME_HEAP_KB * 1024;
u32 __ctru_linear_heap_size = GAME_LINEAR_KB * 1024;
#elif defined(FOOTPRINT)
unsigned int __stacksize__ = 64 * 1024;
u32 __ctru_heap_size = 512 * 1024;
u32 __ctru_linear_heap_size = 32 * 1024;
#elif defined(SMOKE_THREAD_STRESS)
// UnitTests starts 2048 short-lived threads before joining them.
unsigned int __stacksize__ = 512 * 1024;
u32 __ctru_heap_size = 24 * 1024 * 1024;
u32 __ctru_linear_heap_size = 2 * 1024 * 1024;
#elif defined(SMOKE_EXE)
// Leave space for the two 2-million-element arrays in DynamicGenerics.
unsigned int __stacksize__ = 512 * 1024;
u32 __ctru_heap_size = 6 * 1024 * 1024;
u32 __ctru_linear_heap_size = 2 * 1024 * 1024;
#else
unsigned int __stacksize__ = 256 * 1024;
// The package test needs space for workers, but has no GPU assets.
u32 __ctru_heap_size = 3 * 1024 * 1024;
u32 __ctru_linear_heap_size = 128 * 1024;
#endif
#elif defined(OGC)
#include <gccore.h>
#include <sys/iosupport.h>
#elif defined(WUT)
#include <coreinit/debug.h>
#include <whb/log.h>
#include <whb/proc.h>
#include <coreinit/time.h>
#include <whb/log_console.h>
#include <coreinit/thread.h>
#elif defined(SONY_PSP)
#include <pspkernel.h>
PSP_MODULE_INFO("PackageSmoke", 0, 1, 0);
PSP_MAIN_THREAD_ATTR(PSP_THREAD_ATTR_USER | PSP_THREAD_ATTR_VFPU);
PSP_MAIN_THREAD_STACK_SIZE_KB(256);
PSP_HEAP_SIZE_KB(4096);
#elif defined(SONY_VITA)
#include <psp2/kernel/clib.h>
unsigned int sceUserMainThreadStackSize = 256 * 1024;
#endif

#ifdef GAME_LOOP
#include "tests/GameLoop/metrics.h"
#elif defined(CONCURRENCY)
#include "tests/Concurrency/metrics.h"
#endif

#if defined(SMOKE_EXE)
#include <stdlib.h>
void SystemNative_Exit(int code)
{
#if defined(CTR)
    // Environment.Exit bypasses main's return path, including on successful tests.
    extern volatile int smoke_result;
    extern void smoke_report(int, int);
    smoke_result = code;
    smoke_report(code, 0);
    printf("PackageSmoke exit %d\n", code);
    fflush(stdout);
    while (aptMainLoop()) gspWaitForVBlank();
#endif
    exit(code);
}
#endif

// Console.WriteLine of the tests (tests/Console.cs).
void smoke_write(const unsigned short *text, int length)
{
    for (int i = 0; i < length; i++)
    {
        int ch = text[i] < 128 ? text[i] : '?';
        putchar(ch);
#if defined(CTR)
        static FILE *log;
        if (!log) log = fopen("sdmc:/smoke.log", "w");
        if (log)
        {
            fputc(ch, log);
            if (ch == '\n') fflush(log);
        }
#endif
    }
}

#if defined(CTR) && defined(FOOTPRINT)
#include "tests/Footprint/metrics.h"
#endif

#if defined(SMOKE_EXE)
// The "main" of the test, which the build renames. It starts the runtime and runs Main.
extern int nativeaot_main(int argc, char **argv);
static int package_smoke_run(void)
{
    char name[] = "SmokeTest";
    char *args[] = {name, NULL};
    return nativeaot_main(1, args);
}
#else
extern int package_smoke_run(void);
#endif
// Allow headless emulators to read the return value even without stdout.
volatile int smoke_result = -1;

volatile int smoke_stage;
void smoke_report(int value, int detail)
{
    smoke_stage = value;
#ifdef FOOTPRINT_METRICS
    footprint_report(value, detail);
    if (value >= 10 && value <= 17) return;
#endif
#if defined(WUT)
    OSReport("PackageSmoke %d %x\n", value, detail);
#elif defined(SONY_VITA)
    sceClibPrintf("PackageSmoke %d %x\n", value, detail);
#elif defined(OGC)
    SYS_Report("PackageSmoke %d %x\n", value, detail);
    printf("PackageSmoke %d %x\n", value, detail);
#else
    printf("PackageSmoke %d %x\n", value, detail);
#endif
}

#if defined(DS) || defined(CTR) || defined(OGC)
// Copy the standard output to the debug output of the system as well, so that emulators can pass it to the host. The
// writes do nothing on a console. libnds and libctru can send the standard error there.
static const devoptab_t *screen;
static devoptab_t screen_and_debug;
static ssize_t write_screen_and_debug(struct _reent *r, void *fd, const char *ptr, size_t len)
{
#if defined(DS)
    nocashWrite(ptr, len);
#else
    // Each call is a line of its own in an emulator's log, and the standard output can come a character at a time.
    static char line[256];
    static size_t used;
    for (size_t i = 0; i < len; i++)
    {
        if (ptr[i] != '\n')
            line[used++] = ptr[i];
        if (ptr[i] == '\n' || used == sizeof(line))
        {
#if defined(CTR)
            svcOutputDebugString(line, used);
#else
            SYS_Report("%.*s\n", (int)used, line);
#endif
            used = 0;
        }
    }
#endif
    return screen->write_r(r, fd, ptr, len);
}
#endif

#ifdef WUT
static OSThread worker;
static unsigned char stack[512 * 1024] __attribute__((aligned(32)));
static int run(int argc, void *arg)
{
    return package_smoke_run();
}
#endif

int main(void)
{
#if defined(DS)
    consoleDemoInit();
    consoleDebugInit(DebugDevice_NOCASH);
    screen = devoptab_list[STD_OUT];
    screen_and_debug = *screen;
    screen_and_debug.write_r = write_screen_and_debug;
    devoptab_list[STD_OUT] = &screen_and_debug;
    tickInit();
#ifdef OVERLAYS
    // The DS storage backend opens the ROM before any bank is loaded.
    extern int nds_prepare_storage(const char*);
    extern void overlay_preload(void);
    if (!nds_prepare_storage(NDS_ROM_PATH))
    {
        smoke_result = -3;
        for (;;) swiWaitForVBlank();
    }
    overlay_preload();
#endif
#elif defined(WUT) && !defined(WIIU_HEADLESS)
    WHBProcInit();
    WHBLogConsoleInit();
#elif defined(CTR)
#if defined(GAME_VRAM) || (!defined(SMOKE_EXE) && !defined(GAME_LOOP))
    gfxInit(GSP_RGB565_OES, GSP_RGB565_OES, true);
#else
    gfxInitDefault();
#endif
    consoleInit(GFX_TOP, NULL);
    consoleDebugInit(debugDevice_SVC);
    screen = devoptab_list[STD_OUT];
    screen_and_debug = *screen;
    screen_and_debug.write_r = write_screen_and_debug;
    devoptab_list[STD_OUT] = &screen_and_debug;
#elif defined(OGC)
    VIDEO_Init();
    GXRModeObj *mode = VIDEO_GetPreferredMode(NULL);
    void *xfb = MEM_K0_TO_K1(SYS_AllocateFramebuffer(mode));
    console_init(xfb, 20, 20, mode->fbWidth, mode->xfbHeight, mode->fbWidth * VI_DISPLAY_PIX_SZ);
    VIDEO_Configure(mode);
    VIDEO_SetNextFramebuffer(xfb);
    VIDEO_SetBlack(false);
    VIDEO_Flush();
    VIDEO_WaitVSync();
    screen = devoptab_list[STD_OUT];
    screen_and_debug = *screen;
    screen_and_debug.write_r = write_screen_and_debug;
    devoptab_list[STD_OUT] = &screen_and_debug;
#endif
    smoke_result = -2;
    smoke_report(smoke_result, 0);
#ifdef WUT
    if (!OSCreateThread(&worker, run, 0, NULL, stack + sizeof(stack), sizeof(stack), 16, OS_THREAD_ATTRIB_AFFINITY_CPU1))
        return 2;
    OSResumeThread(&worker);
    int status;
    // Draw only after managed work finishes. Concurrent WHB refreshes can stall Cemu.
    OSJoinThread(&worker, &status);
#ifndef WIIU_HEADLESS
    WHBLogPrintf("PackageSmoke result %d", status);
#ifdef CONCURRENCY
    for (int i = 0; i < 8; ++i)
    {
        volatile int* row = benchmarkRows[i];
        if (row[1])
            WHBLogPrintf("%d %d %d %d %d %d %d %d", i, row[1], row[2], row[3], row[4], row[5], row[6], row[7]);
    }
#endif
    WHBLogConsoleDraw();
#endif
    smoke_result = status;
#else
    smoke_result = package_smoke_run();
#endif
    smoke_report(smoke_result, 0);
#if defined(DS) && defined(OVERLAYS)
    extern volatile unsigned overlay_loads, overlay_hits, overlay_peak;
    printf("Loads %u hits %u peak %u\n", overlay_loads, overlay_hits, overlay_peak);
#endif
    // The last line of the output. eng/embedded/emulator/run.sh waits for it and takes the code as the exit code.
    printf("PackageSmoke exit %d\n", smoke_result);
    fflush(stdout);
#if defined(WUT)
    // Emulators log OSReport, not the standard output.
    OSReport("PackageSmoke exit %d\n", smoke_result);
#endif
#if defined(DS)
    for (;;) swiWaitForVBlank();
#elif defined(CTR)
    while (aptMainLoop()) gspWaitForVBlank();
#elif defined(OGC)
    for (;;) VIDEO_WaitVSync();
#elif defined(SONY_PSP)
    sceKernelSleepThread();
#elif defined(WIIU_HEADLESS)
    // Keep OSReport and the result in RAM available to the emulator test runner.
    for (;;) OSSleepTicks(OSMillisecondsToTicks(100));
#elif defined(WUT)
    while (WHBProcIsRunning()) OSSleepTicks(OSMillisecondsToTicks(100));
    WHBLogConsoleFree();
    WHBProcShutdown();
#endif
    return smoke_result == SMOKE_EXPECTED ? 0 : 1;
}
