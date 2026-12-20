// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The generic atomic library functions that LLVM calls for atomic operations on misaligned addresses
// (see "Llvm::emitAtomicForAddress" in the JIT). The 32-bit x86 heap aligns 8-byte fields only to 4 bytes,
// and its locked instructions, including "cmpxchg8b", accept any address. The Microsoft C runtime has no
// "libatomic", so define them here. The runtime defaults to __stdcall (/Gz); LLVM calls them with the C
// convention. The memory order arguments are ignored: the locked instructions are sequentially consistent.

#include <stddef.h>
#include <stdint.h>
#include <string.h>
#include <intrin.h>

#ifndef _M_IX86
#error This file is only for 32-bit x86 with the Microsoft compiler.
#endif

// FAST_FAIL_FATAL_APP_EXIT from winnt.h: the JIT emits atomics of at most 8 bytes.
#define FAIL_UNSUPPORTED_SIZE() __fastfail(7)

extern "C" bool __cdecl __atomic_compare_exchange(
    size_t size, void* ptr, void* expected, void* desired, int successOrder, int failureOrder)
{
    switch (size)
    {
        case 1:
        {
            char comparand = *(char*)expected;
            char previous = _InterlockedCompareExchange8((volatile char*)ptr, *(char*)desired, comparand);
            *(char*)expected = previous;
            return previous == comparand;
        }
        case 2:
        {
            short comparand;
            short value;
            memcpy(&comparand, expected, sizeof(comparand));
            memcpy(&value, desired, sizeof(value));
            short previous = _InterlockedCompareExchange16((volatile short*)ptr, value, comparand);
            memcpy(expected, &previous, sizeof(previous));
            return previous == comparand;
        }
        case 4:
        {
            long comparand;
            long value;
            memcpy(&comparand, expected, sizeof(comparand));
            memcpy(&value, desired, sizeof(value));
            long previous = _InterlockedCompareExchange((volatile long*)ptr, value, comparand);
            memcpy(expected, &previous, sizeof(previous));
            return previous == comparand;
        }
        case 8:
        {
            int64_t comparand;
            int64_t value;
            memcpy(&comparand, expected, sizeof(comparand));
            memcpy(&value, desired, sizeof(value));
            int64_t previous = _InterlockedCompareExchange64((volatile int64_t*)ptr, value, comparand);
            memcpy(expected, &previous, sizeof(previous));
            return previous == comparand;
        }
    }

    FAIL_UNSUPPORTED_SIZE();
    return false;
}

extern "C" void __cdecl __atomic_exchange(size_t size, void* ptr, void* value, void* result, int order)
{
    // Retry the compare-exchange with the latest value until it succeeds.
    uint8_t current[8];
    if (size > sizeof(current))
    {
        FAIL_UNSUPPORTED_SIZE();
    }
    memcpy(current, ptr, size);
    while (!__atomic_compare_exchange(size, ptr, current, value, order, order))
    {
    }
    memcpy(result, current, size);
}
