// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The start and the end of a Windows CE program, its thread locals and its heap.

#include <errno.h>
#include <malloc.h>
#include <reent.h>
#include <stdlib.h>
#include <string.h>
#include "wince.h"

extern char __tdata_start[], __tdata_end[], __tls_size, __tls_align;
extern void (*__init_array_start[])(void), (*__init_array_end[])(void);

uint32_t wince_tls_slot;
const char* wince_log_file __attribute__((weak));

// Thread locals. The EABI puts them 8 bytes after the thread pointer, rounded up to their alignment.

wince_thread* wince_new_thread(void)
{
    size_t align = (size_t)&__tls_align < 8 ? 8 : (size_t)&__tls_align;
    size_t offset = (8 + align - 1) & ~(align - 1);
    char* block = ce_LocalAlloc(0x40, sizeof(wince_thread) + align + offset + (size_t)&__tls_size);
    if (!block)
        return NULL;
    wince_thread* thread = (wince_thread*)block;
    char* tp = (char*)(((uintptr_t)(thread + 1) + align - 1) & ~(uintptr_t)(align - 1));
    *(wince_thread**)tp = thread;
    memcpy(tp + offset, __tdata_start, __tdata_end - __tdata_start);
    thread->block = tp;
    thread->wakeup = ce_CreateEventW(NULL, 0, 0, NULL);
    if (!thread->wakeup)
    {
        ce_LocalFree(block);
        return NULL;
    }
    return thread;
}

void wince_adopt_thread(wince_thread* thread, void* stack)
{
    thread->stackHigh = ((uintptr_t)stack + 0xfff) & ~(uintptr_t)0xfff;
    ce_TlsSetValue(wince_tls_slot, thread->block);
}

void wince_free_thread(wince_thread* thread)
{
    ce_CloseHandle(thread->wakeup);
    if (thread->handle)
        ce_CloseHandle(thread->handle);
    ce_LocalFree(thread);
}

// __aeabi_read_tp calls this for a thread without thread locals: one that the system or another library created.
// Nothing tells when it ends, so they are never freed.
void* wince_attach_thread(void* stack)
{
    wince_thread* thread = wince_new_thread();
    if (!thread)
        ce_TerminateProcess(CE_CURRENT_PROCESS, 3);
    thread->stackSize = (size_t)&__pe_stack_reserve;
    wince_adopt_thread(thread, stack);
    return thread->block;
}

wince_thread* wince_current_thread(void)
{
    return *(wince_thread**)__builtin_thread_pointer();
}

int* __errno(void)
{
    return &wince_current_thread()->error;
}

// The program.

int main(int argc, char** argv);

__attribute__((noreturn)) void _exit(int code)
{
    ce_TerminateProcess(CE_CURRENT_PROCESS, (uint32_t)code);
    for (;;)
        ce_Sleep(CE_INFINITE);
}

// newlib calls this after the functions of .fini_array. Only the start files of GCC have code for it.
void _fini(void) { }

// The tables of the compiler name these functions, but nothing unwinds: the exceptions of C# are emulated. Those of GCC
// also save registers of coprocessors that the processors here do not have.
void __aeabi_unwind_cpp_pr0(void) { abort(); }
void __aeabi_unwind_cpp_pr1(void) { abort(); }
void __aeabi_unwind_cpp_pr2(void) { abort(); }

intptr_t (*wince_get_window_entry(void))(HANDLE, uint32_t, uintptr_t, intptr_t)
{
    return wince_window_entry;
}

void wince_main(void* stack)
{
    wince_tls_slot = ce_TlsCall(0, 0);
    wince_attach_thread(stack);
    for (void (**init)(void) = __init_array_start; init < __init_array_end; init++)
        (*init)();
    static char name[WINCE_PATH * 3] = "app";
    wince_module_path(name, sizeof(name));
    static char* arguments[] = {name, NULL};
    exit(main(1, arguments));
}

// The heap. A block starts with its real address and its size, so that memalign and free work with the heap of the
// system, which has no aligned blocks and aligns to 8 bytes.

typedef struct { void* block; size_t size; } header;

void* _memalign_r(struct _reent* reent, size_t align, size_t size)
{
    (void)reent;
    if (align < 8)
        align = 8;
    size_t total = size + sizeof(header) + (align > 8 ? align : 0);
    char* block = total < size ? NULL : ce_LocalAlloc(0, total);
    if (!block)
    {
        errno = ENOMEM;
        return NULL;
    }
    char* result = (char*)(((uintptr_t)block + sizeof(header) + align - 1) & ~(uintptr_t)(align - 1));
    ((header*)result)[-1] = (header){block, size};
    return result;
}

void _free_r(struct _reent* reent, void* memory)
{
    (void)reent;
    if (memory)
        ce_LocalFree(((header*)memory)[-1].block);
}

void* _realloc_r(struct _reent* reent, void* memory, size_t size)
{
    if (!memory)
        return _memalign_r(reent, 8, size);
    size_t old = ((header*)memory)[-1].size;
    void* result = _memalign_r(reent, 8, size);
    if (result)
    {
        memcpy(result, memory, old < size ? old : size);
        _free_r(reent, memory);
    }
    return result;
}

void* _calloc_r(struct _reent* reent, size_t count, size_t size)
{
    size_t total;
    if (__builtin_mul_overflow(count, size, &total))
    {
        errno = ENOMEM;
        return NULL;
    }
    void* result = _memalign_r(reent, 8, total);
    return result ? memset(result, 0, total) : NULL;
}

void* _malloc_r(struct _reent* reent, size_t size) { return _memalign_r(reent, 8, size); }
void* malloc(size_t size) { return _memalign_r(NULL, 8, size); }
void free(void* memory) { _free_r(NULL, memory); }
void* realloc(void* memory, size_t size) { return _realloc_r(NULL, memory, size); }
void* calloc(size_t count, size_t size) { return _calloc_r(NULL, count, size); }
void* memalign(size_t align, size_t size) { return _memalign_r(NULL, align, size); }
void* aligned_alloc(size_t align, size_t size) { return _memalign_r(NULL, align, size); }
size_t malloc_usable_size(void* memory) { return memory ? ((header*)memory)[-1].size : 0; }

int posix_memalign(void** result, size_t align, size_t size)
{
    *result = _memalign_r(NULL, align, size);
    return *result ? 0 : ENOMEM;
}

// The locks of newlib, whose own versions do nothing.

struct __lock { ce_lock lock; volatile int32_t state; };

static void ready(struct __lock* lock)
{
    // The locks of the C library itself are static and get their critical section at the first use.
    while (lock->state != 2)
    {
        if (ce_InterlockedCompareExchange(&lock->state, 1, 0) == 0)
        {
            ce_InitializeCriticalSection(&lock->lock);
            ce_InterlockedCompareExchange(&lock->state, 2, 1);
        }
        else if (lock->state != 2)
            ce_Sleep(1);
    }
}

struct __lock __lock___sfp_recursive_mutex, __lock___atexit_recursive_mutex, __lock___at_quick_exit_mutex,
    __lock___malloc_recursive_mutex, __lock___env_recursive_mutex, __lock___tz_mutex, __lock___dd_hash_mutex,
    __lock___arc4random_mutex;

void __retarget_lock_init(struct __lock** lock) { *lock = calloc(1, sizeof(struct __lock)); }
void __retarget_lock_init_recursive(struct __lock** lock) { __retarget_lock_init(lock); }
void __retarget_lock_close(struct __lock* lock)
{
    if (lock->state == 2)
        ce_DeleteCriticalSection(&lock->lock);
    free(lock);
}
void __retarget_lock_close_recursive(struct __lock* lock) { __retarget_lock_close(lock); }
void __retarget_lock_acquire(struct __lock* lock) { ready(lock); ce_EnterCriticalSection(&lock->lock); }
void __retarget_lock_acquire_recursive(struct __lock* lock) { __retarget_lock_acquire(lock); }
int __retarget_lock_try_acquire(struct __lock* lock) { ready(lock); return ce_TryEnterCriticalSection(&lock->lock); }
int __retarget_lock_try_acquire_recursive(struct __lock* lock) { return __retarget_lock_try_acquire(lock); }
void __retarget_lock_release(struct __lock* lock) { ce_LeaveCriticalSection(&lock->lock); }
void __retarget_lock_release_recursive(struct __lock* lock) { ce_LeaveCriticalSection(&lock->lock); }
