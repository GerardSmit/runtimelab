// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The default host of an app for a console: opens a text console where the system has one, so that Console.WriteLine is
// visible, runs the app and waits until the user leaves. The build passes the sizes (ConsoleMemorySize and others) as
// NATIVEAOT_* macros.
//
// With the OutputType WinExe, the build defines NATIVEAOT_WINEXE. The app then has the screen for itself: the host only
// sets the sizes and runs the app. See docs/using-nativeaot/consoles.md.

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
#elif defined(WINCE)
#include <pthread.h>
#include <unistd.h>
#include "wince.h"
#endif

#if defined(NATIVEAOT_WINEXE)
// No text console.
#elif defined(WINCE)
// A window with the output of the app, in a text field that the user can scroll. The app runs on a thread of its own, so
// that the window keeps reacting. "OK" in the title bar ends the program.
#define WM_DESTROY 0x0002
#define WM_SIZE 0x0005
#define WM_CLOSE 0x0010
#define WM_COMMAND 0x0111
#define EM_SETSEL 0x00b1
#define EM_REPLACESEL 0x00c2
#define EM_LIMITTEXT 0x00c5
#define TEXT_LIMIT 30000
static HANDLE text_field;
static volatile int exit_code;

intptr_t wince_window_proc(HANDLE window, uint32_t message, uintptr_t w, intptr_t l)
{
    switch (message)
    {
        case WM_SIZE:
            ce_MoveWindow(text_field, 0, 0, l & 0xffff, (l >> 16) & 0xffff, 1);
            return 0;
        case WM_COMMAND:
            if ((w & 0xffff) != 1) // IDOK
                break;
        // fall through
        case WM_CLOSE:
        case WM_DESTROY:
            ce_PostQuitMessage(0);
            return 0;
    }
    return ce_DefWindowProcW(window, message, w, l);
}

// Shows the output in parts. A character of more than one byte can be split between two calls, so its start is kept.
void wince_show_output(const char *text, size_t length)
{
    static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
    static char part[256];
    static size_t used, shown;
    if (!text_field)
        return;
    pthread_mutex_lock(&lock);
    for (size_t i = 0; i < length; i++)
    {
        // The text field wants a carriage return as well.
        if (text[i] == '\n')
            part[used++] = '\r';
        part[used++] = text[i];
        bool last = i + 1 == length;
        if (!last && used < sizeof(part) - 2)
            continue;
        size_t end = used;
        while (end > 0 && (part[end - 1] & 0xc0) == 0x80)
            end--;
        unsigned char first = end > 0 ? part[end - 1] : 0;
        size_t size = first >= 0xf0 ? 4 : first >= 0xe0 ? 3 : 2;
        // Keep a character that is not complete. Anything else ends here.
        end = first >= 0xc0 && used - (end - 1) < size ? end - 1 : used;
        char rest[4];
        size_t left = used - end;
        for (size_t n = 0; n < left; n++)
            rest[n] = part[end + n];
        part[end] = 0;
        WCHAR wide[sizeof(part)];
        int count = wince_utf16(part, wide, sizeof(part));
        if (count > 0)
        {
            if (shown + count > TEXT_LIMIT)
            {
                // Take the first half away, for the limit of the text field.
                static const WCHAR nothing[1];
                ce_SendMessageW(text_field, EM_SETSEL, 0, TEXT_LIMIT / 2);
                ce_SendMessageW(text_field, EM_REPLACESEL, 0, (intptr_t)nothing);
                shown -= TEXT_LIMIT / 2;
            }
            ce_SendMessageW(text_field, EM_SETSEL, shown, shown);
            ce_SendMessageW(text_field, EM_REPLACESEL, 0, (intptr_t)wide);
            shown += count;
        }
        for (size_t n = 0; n < left; n++)
            part[n] = rest[n];
        used = left;
    }
    pthread_mutex_unlock(&lock);
}
#elif defined(DS) || defined(CTR) || defined(OGC)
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
#endif

#if defined(WUT)
static OSThread app_thread;
static unsigned char app_stack[NATIVEAOT_STACK_SIZE] __attribute__((aligned(32)));
static int run_app(int argc, void *argv)
{
    return nativeaot_main(argc, argv);
}
#endif

#if !defined(NATIVEAOT_WINEXE)
static void open_console(void)
{
#if defined(DS)
    consoleDemoInit();
    consoleDebugInit(DebugDevice_NOCASH);
    screen = devoptab_list[STD_OUT];
    screen_and_debug = *screen;
    screen_and_debug.write_r = write_screen_and_debug;
    devoptab_list[STD_OUT] = &screen_and_debug;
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
#elif defined(WINCE)
    // The title is the name of the program.
    static const WCHAR class_name[] = {'N', 'a', 't', 'i', 'v', 'e', 'A', 'O', 'T', 0};
    static const WCHAR edit[] = {'E', 'D', 'I', 'T', 0};
    char path[WINCE_PATH * 3] = "app";
    wince_module_path(path, sizeof(path));
    char *title = path, *end = NULL;
    for (char *c = path; *c; c++)
    {
        if (*c == '/')
            title = c + 1;
        else if (*c == '.')
            end = c;
    }
    if (end > title)
        *end = 0;
    WCHAR wide[WINCE_PATH];
    if (wince_utf16(title, wide, WINCE_PATH) < 0)
        wide[0] = 0;
    HANDLE instance = ce_GetModuleHandleW(NULL);
    // The color of a window.
    ce_windowclass window_class = { .procedure = wince_window_entry, .instance = instance, .background = (HANDLE)(0x40000005 + 1), .name = class_name };
    ce_RegisterClassW(&window_class);
    // With "OK" (WS_EX_CAPTIONOKBTN), because the X of a Pocket PC only hides a window. At the default place and size.
    const int place = (int)0x80000000;
    HANDLE window = ce_CreateWindowExW(0x80000000, class_name, wide, 0x10000000 /* WS_VISIBLE */, place, place, place, place, NULL, NULL, instance, NULL);
    ce_rect area = {0};
    ce_GetClientRect(window, &area);
    // WS_CHILD, WS_VISIBLE, WS_VSCROLL, ES_MULTILINE, ES_AUTOVSCROLL and ES_READONLY
    text_field = ce_CreateWindowExW(0, edit, NULL, 0x50200844, 0, 0, area.right, area.bottom, window, (HANDLE)100, instance, NULL);
    ce_SendMessageW(text_field, EM_LIMITTEXT, TEXT_LIMIT * 2, 0);
#endif
}

#if defined(WINCE)
static void end_app(int code);
static void *run_app(void *arguments)
{
    end_app(nativeaot_main(1, arguments));
    return NULL;
}

// Runs the app and handles the messages of the window until the user closes it.
static void run_window(char **arguments)
{
    pthread_attr_t attributes;
    pthread_attr_init(&attributes);
    pthread_attr_setstacksize(&attributes, NATIVEAOT_STACK_SIZE);
    pthread_t app;
    if (pthread_create(&app, &attributes, run_app, arguments))
        _exit(1);
    ce_message message;
    while (ce_GetMessageW(&message, NULL, 0, 0) > 0)
    {
        ce_TranslateMessage(&message);
        ce_DispatchMessageW(&message);
    }
    // Other threads can still be running C# code.
    _exit(exit_code);
}
#endif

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
#elif defined(WINCE)
    // The first thread ends the program when the user closes the window.
    for (;;)
        ce_Sleep(0xffffffff);
#endif
}
#endif // !NATIVEAOT_WINEXE

static void end_app(int code)
{
#if defined(NATIVEAOT_WINEXE)
    (void)code;
    fflush(stdout);
#else
    if (code != 0)
        printf("\nExit code: %d\n", code);
    fflush(stdout);
#if defined(WINCE)
    exit_code = code;
#endif
    wait_for_user();
#endif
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

#if defined(DS)
    // The clock of the runtime.
    tickInit();
#endif
#if !defined(NATIVEAOT_WINEXE)
    open_console();
#if defined(WINCE)
    run_window(no_arguments);
#endif
#endif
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
