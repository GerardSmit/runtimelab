// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// clang -femulated-tls on devkitPPC. Each platform supplies per-thread storage
// and installs its own cleanup hook for threads started outside the runtime.
#pragma once

struct EmuTlsObject
{
    size_t size;
    size_t align;
    uintptr_t index;
    const void* initialValue;
};

struct ThreadDestructor
{
    ThreadDestructor* next;
    void (*destructor)(void*);
    void* object;
};

struct EmuTlsBlock
{
    ThreadDestructor* destructors;
    // The size of the stack that the runtime asked for when it created the thread, or 0 (see
    // PalEmbeddedThreadStarted).
    size_t stackSize;
    uintptr_t count;
    void* variables[];
};

static uintptr_t s_emuTlsCount;

// Returns the thread-locals of the current thread, with room for at least the given number of variables. The first
// call of a thread that the runtime did not create (stackSize is 0) hooks its exit.
static EmuTlsBlock* GetTlsBlock(uintptr_t index, size_t stackSize = 0)
{
    EmuTlsBlock* block = (EmuTlsBlock*)GetThreadStorage();
    if (block == nullptr || block->count < index)
    {
        if (block == nullptr && stackSize == 0)
        {
            HookThreadExit();
        }
        uintptr_t oldCount = block != nullptr ? block->count : 0;
        uintptr_t count = __atomic_load_n(&s_emuTlsCount, __ATOMIC_RELAXED) + 16;
        block = (EmuTlsBlock*)realloc(block, sizeof(EmuTlsBlock) + count * sizeof(void*));
        if (block == nullptr)
        {
            abort();
        }
        if (oldCount == 0)
        {
            block->destructors = nullptr;
            block->stackSize = stackSize;
        }
        memset(&block->variables[oldCount], 0, (count - oldCount) * sizeof(void*));
        block->count = count;
        SetThreadStorage(block);
    }
    return block;
}

void PalEmbeddedThreadStarted(size_t stackSize)
{
    GetTlsBlock(0, stackSize);
}

extern "C" void* __emutls_get_address(EmuTlsObject* object)
{
    uintptr_t index = __atomic_load_n(&object->index, __ATOMIC_ACQUIRE);
    if (index == 0)
    {
        // A number lost to a concurrent first access is not reused.
        uintptr_t fresh = __atomic_add_fetch(&s_emuTlsCount, 1, __ATOMIC_RELAXED);
        index = __atomic_compare_exchange_n(&object->index, &index, fresh, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)
            ? fresh : index;
    }

    EmuTlsBlock* block = GetTlsBlock(index);
    void* variable = block->variables[index - 1];
    if (variable == nullptr)
    {
        variable = memalign(object->align > sizeof(void*) ? object->align : sizeof(void*), object->size);
        if (variable == nullptr)
        {
            abort();
        }
        if (object->initialValue != nullptr)
        {
            memcpy(variable, object->initialValue, object->size);
        }
        else
        {
            memset(variable, 0, object->size);
        }
        block->variables[index - 1] = variable;
    }
    return variable;
}

// Registers a destructor for a thread-local object, to run when the thread exits (the destructors of a thread run
// in the reverse order of their registration).
extern "C" int __cxa_thread_atexit(void (*destructor)(void*), void* object, void* dso)
{
    ThreadDestructor* entry = (ThreadDestructor*)malloc(sizeof(ThreadDestructor));
    if (entry == nullptr)
    {
        return -1;
    }
    EmuTlsBlock* block = GetTlsBlock(0);
    entry->destructor = destructor;
    entry->object = object;
    entry->next = block->destructors;
    block->destructors = entry;
    return 0;
}

static void FreeThreadStorage()
{
    EmuTlsBlock* block = (EmuTlsBlock*)GetThreadStorage();
    if (block != nullptr)
    {
        // A destructor can register another one.
        while (block->destructors != nullptr)
        {
            ThreadDestructor* entry = block->destructors;
            block->destructors = entry->next;
            entry->destructor(entry->object);
            free(entry);
            block = (EmuTlsBlock*)GetThreadStorage();
        }
        for (uintptr_t i = 0; i < block->count; i++)
        {
            free(block->variables[i]);
        }
        free(block);
        SetThreadStorage(nullptr);
    }
}
