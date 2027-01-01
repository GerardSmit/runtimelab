// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The default host of an app for a console: opens a text console where the system has one, so that Console.WriteLine is
// visible, runs the app and waits until the user leaves. The build passes the sizes (ConsoleMemorySize and others) as
// NATIVEAOT_* macros. A project that draws graphics brings its own host, see docs/using-nativeaot/consoles.md.

#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>

// The "main" of the app: starts the runtime, runs Main and returns its exit code.
extern int nativeaot_main(int argc, char **argv);

#if defined(NATIVEAOT_MEMORY_SIZE) && !defined(CTR)
// The memory for the GC heap and the runtime.
uint32_t _nativeaot_memory_size = NATIVEAOT_MEMORY_SIZE;
#endif

#if defined(DS)
#include <nds.h>
#include <string.h>
#include <sys/iosupport.h>
unsigned int __stacksize__ = NATIVEAOT_STACK_SIZE;
#elif defined(CTR)
#include <3ds.h>
#include <sys/iosupport.h>
unsigned int __stacksize__ = NATIVEAOT_STACK_SIZE;
// The GC gets the memory that these two leave.
u32 __ctru_heap_size = NATIVEAOT_HEAP_SIZE;
u32 __ctru_linear_heap_size = NATIVEAOT_LINEAR_HEAP_SIZE;
#elif defined(OGC)
#include <gccore.h>
#include <sys/iosupport.h>
#elif defined(WUT)
#include <coreinit/debug.h>
#include <coreinit/thread.h>
#include <coreinit/time.h>
#include <string.h>
#include <sys/iosupport.h>
#include <whb/log.h>
#include <whb/log_console.h>
#include <whb/proc.h>
#elif defined(SONY_PSP)
#include <pspkernel.h>
PSP_MODULE_INFO("NativeAOT", 0, 1, 0);
PSP_MAIN_THREAD_ATTR(PSP_THREAD_ATTR_USER | PSP_THREAD_ATTR_VFPU);
PSP_MAIN_THREAD_STACK_SIZE_KB(NATIVEAOT_STACK_SIZE / 1024);
PSP_HEAP_SIZE_KB(NATIVEAOT_HEAP_SIZE / 1024);
#elif defined(SONY_VITA)
#include <psp2/kernel/processmgr.h>
unsigned int sceUserMainThreadStackSize = NATIVEAOT_STACK_SIZE;
#if defined(NATIVEAOT_HEAP_SIZE)
unsigned int _newlib_heap_size_user = NATIVEAOT_HEAP_SIZE;
#endif
#endif

#if defined(DS) || defined(CTR) || defined(OGC)
// Copy the standard output to the debug output of the system as well, so that emulators can pass it to the PC. The
// consoles ignore the writes. libnds sends the standard error there already, and libctru is told to.
static const devoptab_t *screen;
static devoptab_t screen_and_debug;
static ssize_t write_screen_and_debug(struct _reent *r, void *fd, const char *text, size_t length)
{
#if defined(DS)
    nocashWrite(text, length);
#else
    // Each call is a line of its own in an emulator's log, and the standard output can come a character at a time.
    static char line[256];
    static size_t used;
    for (size_t i = 0; i < length; i++)
    {
        if (text[i] != '\n')
            line[used++] = text[i];
        if (text[i] == '\n' || used == sizeof(line))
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
    return screen->write_r(r, fd, text, length);
}
#elif defined(WUT)
// Collect the standard output in lines for the log console, which draws them when the app has ended.
static ssize_t write_log(struct _reent *r, void *fd, const char *text, size_t length)
{
    static char line[256];
    static size_t used;
    for (size_t i = 0; i < length; i++)
    {
        if (text[i] != '\n')
            line[used++] = text[i];
        if (text[i] == '\n' || used == sizeof(line) - 1)
        {
            line[used] = 0;
            used = 0;
            WHBLogPrint(line);
            OSReport("%s\n", line);
        }
    }
    return length;
}
static const devoptab_t log_output = { .name = "log", .write_r = write_log };

static OSThread app_thread;
static unsigned char app_stack[NATIVEAOT_STACK_SIZE] __attribute__((aligned(32)));
static int run_app(int argc, void *argv)
{
    return nativeaot_main(argc, argv);
}
#endif

static void open_console(void)
{
#if defined(DS)
    consoleDemoInit();
    consoleDebugInit(DebugDevice_NOCASH);
    screen = devoptab_list[STD_OUT];
    screen_and_debug = *screen;
    screen_and_debug.write_r = write_screen_and_debug;
    devoptab_list[STD_OUT] = &screen_and_debug;
    // The clock of the runtime.
    tickInit();
#elif defined(CTR)
    gfxInitDefault();
    consoleInit(GFX_TOP, NULL);
    consoleDebugInit(debugDevice_SVC);
    screen = devoptab_list[STD_OUT];
    screen_and_debug = *screen;
    screen_and_debug.write_r = write_screen_and_debug;
    devoptab_list[STD_OUT] = &screen_and_debug;
#elif defined(OGC)
    VIDEO_Init();
    PAD_Init();
    GXRModeObj *mode = VIDEO_GetPreferredMode(NULL);
    void *framebuffer = MEM_K0_TO_K1(SYS_AllocateFramebuffer(mode));
    console_init(framebuffer, 20, 20, mode->fbWidth, mode->xfbHeight, mode->fbWidth * VI_DISPLAY_PIX_SZ);
    VIDEO_Configure(mode);
    VIDEO_SetNextFramebuffer(framebuffer);
    VIDEO_SetBlack(false);
    VIDEO_Flush();
    VIDEO_WaitVSync();
    screen = devoptab_list[STD_OUT];
    screen_and_debug = *screen;
    screen_and_debug.write_r = write_screen_and_debug;
    devoptab_list[STD_OUT] = &screen_and_debug;
#elif defined(WUT)
    WHBProcInit();
    WHBLogConsoleInit();
    devoptab_list[STD_OUT] = &log_output;
    devoptab_list[STD_ERR] = &log_output;
#endif
}

// Keeps the output on the screen until the user presses Start (or Reset on the GameCube and Wii, and HOME on the Wii U). The PSP and the PS Vita show no text,
// so there the app ends at once.
static void wait_for_user(void)
{
#if defined(DS)
    for (;;)
    {
        swiWaitForVBlank();
        scanKeys();
        if (keysDown() & KEY_START)
            break;
    }
#elif defined(CTR)
    while (aptMainLoop())
    {
        gspWaitForVBlank();
        hidScanInput();
        if (hidKeysDown() & KEY_START)
            break;
    }
    gfxExit();
#elif defined(OGC)
    for (;;)
    {
        VIDEO_WaitVSync();
        PAD_ScanPads();
        // A Wii often has no GameCube controller, and its remote needs large libraries.
        if ((PAD_ButtonsDown(0) & PAD_BUTTON_START) || SYS_ResetButtonDown())
            break;
    }
#elif defined(WUT)
    // Drawing while the app runs can stop an emulator, so the log is drawn here.
    WHBLogConsoleDraw();
    while (WHBProcIsRunning())
        OSSleepTicks(OSMillisecondsToTicks(100));
    WHBLogConsoleFree();
    WHBProcShutdown();
#endif
}

static void end_app(int code)
{
    if (code != 0)
        printf("\nExit code: %d\n", code);
    fflush(stdout);
    wait_for_user();
}

// Environment.Exit, and an app that ends with an unhandled exception.
void SystemNative_Exit(int32_t code)
{
    end_app(code);
#if defined(SONY_PSP)
    sceKernelExitGame();
#elif defined(SONY_VITA)
    sceKernelExitProcess(code);
#endif
    exit(code);
}

int main(int argc, char **argv)
{
    // Some loaders pass no arguments, but the runtime needs the name of the program.
    static char name[] = "app";
    static char *no_arguments[] = { name, NULL };
    (void)argc;
    (void)argv;

    open_console();
#if defined(WUT)
    // The runtime needs managed code to run on CPU 1.
    int code = -1;
    if (OSCreateThread(&app_thread, run_app, 1, (void *)no_arguments, app_stack + sizeof(app_stack), sizeof(app_stack), 16, OS_THREAD_ATTRIB_AFFINITY_CPU1))
    {
        OSResumeThread(&app_thread);
        OSJoinThread(&app_thread, &code);
    }
#else
    int code = nativeaot_main(1, no_arguments);
#endif
    end_app(code);
#if defined(SONY_PSP)
    sceKernelExitGame();
#elif defined(SONY_VITA)
    sceKernelExitProcess(code);
#endif
    return code;
}
