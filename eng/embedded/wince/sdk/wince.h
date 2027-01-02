// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef __WINCE_H__
#define __WINCE_H__

// The functions of coredll.dll that the runtime library of Windows CE (this folder) uses, and what its files share.
// Each function is a stub of imports.inc, with the prefix "ce_". Only functions without 64-bit arguments are imported:
// Windows CE passes those in any register pair and aligns the stack to 4 bytes, where the EABI of our code wants an
// even register and 8 bytes. Every entry from the system (the program, a thread, a window procedure) therefore goes
// through a stub in start.S that aligns the stack.

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C"
{
#endif

typedef void* HANDLE;
typedef uint16_t WCHAR;

// A CRITICAL_SECTION takes 20 bytes. It is recursive.
typedef struct { uint32_t words[8]; } ce_lock;
typedef struct { uint16_t year, month, dayOfWeek, day, hour, minute, second, milliseconds; } ce_systemtime;
// A FILETIME. It is no uint64_t because Windows CE only aligns it to 4 bytes.
typedef struct { uint32_t low, high; } ce_filetime;
typedef struct
{
    uint32_t attributes;
    ce_filetime creation, access, write;
    uint32_t sizeHigh, sizeLow, oid;
    WCHAR name[260];
} ce_finddata;
typedef struct { uint32_t length, load, totalPhys, availPhys, totalPage, availPage, totalVirtual, availVirtual; } ce_memorystatus;

#define CE_INVALID_HANDLE ((HANDLE)-1)
#define CE_INFINITE 0xffffffffu
#define CE_WAIT_TIMEOUT 0x102u
#define CE_CURRENT_PROCESS ((HANDLE)66)

void* ce_VirtualAlloc(void* address, uint32_t size, uint32_t type, uint32_t protect);
int ce_VirtualFree(void* address, uint32_t size, uint32_t type);
void* ce_LocalAlloc(uint32_t flags, uint32_t size);
void* ce_LocalFree(void* memory);
void ce_GlobalMemoryStatus(ce_memorystatus* status);

HANDLE ce_CreateThread(void* security, uint32_t stackSize, uint32_t (*start)(void*), void* argument, uint32_t flags, uint32_t* id);
uint32_t ce_ResumeThread(HANDLE thread);
uint32_t ce_TlsCall(uint32_t type, uint32_t slot);
int ce_TlsSetValue(uint32_t slot, void* value);
void ce_Sleep(uint32_t milliseconds);
HANDLE ce_CreateEventW(void* security, int manualReset, int initialState, const WCHAR* name);
int ce_EventModify(HANDLE event, uint32_t action);
uint32_t ce_WaitForSingleObject(HANDLE handle, uint32_t milliseconds);
void ce_InitializeCriticalSection(ce_lock* lock);
void ce_DeleteCriticalSection(ce_lock* lock);
void ce_EnterCriticalSection(ce_lock* lock);
void ce_LeaveCriticalSection(ce_lock* lock);
int ce_TryEnterCriticalSection(ce_lock* lock);
int32_t ce_InterlockedCompareExchange(volatile int32_t* target, int32_t value, int32_t comparand);

uint32_t ce_GetTickCount(void);
int ce_QueryPerformanceCounter(ce_filetime* count);
int ce_QueryPerformanceFrequency(ce_filetime* frequency);
void ce_GetSystemTime(ce_systemtime* time);
int ce_SystemTimeToFileTime(const ce_systemtime* time, ce_filetime* fileTime);

HANDLE ce_CreateFileW(const WCHAR* path, uint32_t access, uint32_t share, void* security, uint32_t disposition, uint32_t flags, HANDLE templateFile);
int ce_ReadFile(HANDLE file, void* buffer, uint32_t size, uint32_t* read, void* overlapped);
int ce_WriteFile(HANDLE file, const void* buffer, uint32_t size, uint32_t* written, void* overlapped);
uint32_t ce_SetFilePointer(HANDLE file, int32_t distance, int32_t* distanceHigh, uint32_t method);
uint32_t ce_GetFileSize(HANDLE file, uint32_t* sizeHigh);
int ce_SetEndOfFile(HANDLE file);
int ce_FlushFileBuffers(HANDLE file);
int ce_CloseHandle(HANDLE handle);
int ce_DeleteFileW(const WCHAR* path);
int ce_MoveFileW(const WCHAR* from, const WCHAR* to);
int ce_CreateDirectoryW(const WCHAR* path, void* security);
int ce_RemoveDirectoryW(const WCHAR* path);
HANDLE ce_FindFirstFileW(const WCHAR* pattern, ce_finddata* data);
int ce_FindNextFileW(HANDLE find, ce_finddata* data);
int ce_FindClose(HANDLE find);
uint32_t ce_GetFileAttributesW(const WCHAR* path);
uint32_t ce_GetModuleFileNameW(HANDLE module, WCHAR* path, uint32_t length);

HANDLE ce_LoadLibraryW(const WCHAR* name);
int ce_FreeLibrary(HANDLE module);
HANDLE ce_GetModuleHandleW(const WCHAR* name);
void* ce_GetProcAddressW(HANDLE module, const WCHAR* name);

uint32_t ce_GetLastError(void);
void ce_OutputDebugStringW(const WCHAR* text);
int ce_TerminateProcess(HANDLE process, uint32_t code);
int ce_CeGenRandom(uint32_t length, void* buffer);

// Windows and drawing, for a host.
typedef struct { int32_t left, top, right, bottom; } ce_rect;
typedef struct { HANDLE window; uint32_t message; uintptr_t w, l; uint32_t time; int32_t x, y; } ce_message;
typedef struct
{
    uint32_t style;
    intptr_t (*procedure)(HANDLE window, uint32_t message, uintptr_t w, intptr_t l);
    int classExtra, windowExtra;
    HANDLE instance, icon, cursor, background;
    const WCHAR* menu;
    const WCHAR* name;
} ce_windowclass;
// A BITMAPINFO with 32 bits for each pixel: 0x00RRGGBB.
typedef struct
{
    uint32_t size;
    int32_t width, height; // A negative height: the first row is at the top.
    uint16_t planes, bits;
    uint32_t compression, imageSize;
    int32_t xPelsPerMeter, yPelsPerMeter;
    uint32_t colorsUsed, colorsImportant, colors[1];
} ce_bitmapinfo;

uint16_t ce_RegisterClassW(const ce_windowclass* class_);
HANDLE ce_CreateWindowExW(uint32_t exStyle, const WCHAR* class_, const WCHAR* title, uint32_t style, int x, int y, int width, int height,
                          HANDLE parent, HANDLE menu, HANDLE instance, void* argument);
intptr_t ce_DefWindowProcW(HANDLE window, uint32_t message, uintptr_t w, intptr_t l);
int ce_GetMessageW(ce_message* message, HANDLE window, uint32_t first, uint32_t last);
int ce_PeekMessageW(ce_message* message, HANDLE window, uint32_t first, uint32_t last, uint32_t remove);
int ce_TranslateMessage(const ce_message* message);
intptr_t ce_DispatchMessageW(const ce_message* message);
void ce_PostQuitMessage(int code);
intptr_t ce_SendMessageW(HANDLE window, uint32_t message, uintptr_t w, intptr_t l);
int ce_SetWindowTextW(HANDLE window, const WCHAR* text);
int ce_MoveWindow(HANDLE window, int x, int y, int width, int height, int repaint);
int ce_GetClientRect(HANDLE window, ce_rect* rect);
int16_t ce_GetAsyncKeyState(int key);
HANDLE ce_GetDC(HANDLE window);
int ce_ReleaseDC(HANDLE window, HANDLE dc);
HANDLE ce_CreateCompatibleDC(HANDLE dc);
int ce_DeleteDC(HANDLE dc);
HANDLE ce_CreateDIBSection(HANDLE dc, const ce_bitmapinfo* info, uint32_t usage, void** pixels, HANDLE section, uint32_t offset);
HANDLE ce_SelectObject(HANDLE dc, HANDLE object);
int ce_DeleteObject(HANDLE object);
int ce_BitBlt(HANDLE dc, int x, int y, int width, int height, HANDLE source, int sourceX, int sourceY, uint32_t operation);

// The window procedure of the host, and the stub that aligns the stack and calls it, for ce_windowclass.procedure.
intptr_t wince_window_proc(HANDLE window, uint32_t message, uintptr_t w, intptr_t l);
intptr_t wince_window_entry(HANDLE window, uint32_t message, uintptr_t w, intptr_t l);
// For C#, which can't take the address of a C function.
intptr_t (*wince_get_window_entry(void))(HANDLE window, uint32_t message, uintptr_t w, intptr_t l);

// What this library keeps for each thread. The thread pointer of the EABI points at a pointer to it, and the
// thread locals follow.
#define WINCE_KEYS 32
typedef struct wince_thread
{
    void* (*start)(void*);
    void* argument;
    void* result;
    HANDLE handle;
    HANDLE wakeup;                  // The event that the thread waits for in a condition.
    struct wince_thread* nextWaiter;
    bool waiting;
    bool detached;
    bool finished;
    int error;                      // errno
    uintptr_t stackHigh;
    size_t stackSize;
    const void* values[WINCE_KEYS];
    void* block;
} wince_thread;

extern uint32_t wince_tls_slot;
wince_thread* wince_current_thread(void);
// Gives the thread its thread locals. A thread that the program did not create itself gets them at its first use.
wince_thread* wince_new_thread(void);
void wince_adopt_thread(wince_thread* thread, void* stack);
void wince_free_thread(wince_thread* thread);
void wince_run_destructors(wince_thread* thread);
// The stub that CreateThread starts, and the function that it calls.
uint32_t wince_thread_entry(void* thread);

// The stack of the first thread, set by the linker script.
extern char __pe_stack_reserve;

// Converts between the paths of the C library, UTF-8 with slashes, and those of Windows CE, which are always absolute.
#define WINCE_PATH 260
bool wince_path(const char* path, WCHAR* result);
void wince_module_path(char* path, size_t size);
// Returns the number of characters, or -1 if the text is not valid UTF-8 or does not fit with its zero.
int wince_utf16(const char* text, WCHAR* result, size_t size);

// The file descriptors of sockets: posix.c has the descriptors, and socket.c, which only programs with sockets link, has
// the sockets.
int wince_new_socket(HANDLE socket);
HANDLE wince_socket(int fd);
__attribute__((weak)) int wince_close_socket(HANDLE socket);

// If not null, the file that gets a copy of the standard output and error. The host can set it before main runs.
extern const char* wince_log_file;
void wince_debug_output(const char* text, size_t length);
// The host can define this to show the standard output and error to the user.
void wince_show_output(const char* text, size_t length);

#ifdef __cplusplus
}
#endif

#endif // __WINCE_H__
