// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "daccess.h"
#include "CommonTypes.h"
#include "CommonMacros.h"
#include "CommonMacros.inl"
#include "Pal.h"
#include "rhassert.h"
#include "thread.h"
#include "ThreadLocal.h"

#ifdef TARGET_OSX
#include <mach/mach.h>
#include "ShadowStackHeader.h"
#endif

// Each thread has two stacks: the native (LLVM) stack, which grows down and holds native frames, the data of
// "localloc" and locals that are not GC references, and the shadow stack, which grows up and holds the GC
// references, so that the GC can scan it. Code generated for managed methods checks both against these limits
// and calls "RhpFailFastForStackOverflow" when one would overflow, see "emitShadowStackOverflowCheck" and
// "emitNativeStackOverflowCheck" in the LLVM JIT. On native targets, small shadow frames rely on the no-access
// region at the end of the shadow stack instead, see "isShadowFrameProbedByGuardPage". Code that runs before a
// thread is attached does not use the shadow stack, so the limits are always set when generated code reads them.
// On macOS, it reads the copies of the limits in the header of the shadow stack, see ShadowStackHeader.h.
//
#ifdef HOST_WASM
extern "C" { void* LLVM_RUNTIME_WASM_GLOBAL RhpShadowStackLimit = nullptr; }
#else
extern "C" LLVM_RUNTIME_THREAD_LOCAL void* RhpShadowStackLimit = nullptr;
#endif
extern "C" LLVM_RUNTIME_THREAD_LOCAL void* RhpNativeStackLimit = nullptr;

// Above the shadow stack limit: room for what is stored before a frame is checked, the transition frames of the
// reverse P/Invoke helpers and the alignment padding before them.
static const size_t SHADOW_STACK_GUARD_SIZE = 16 * 1024;

// Below the native stack limit: room for the native code that runs on top of a "localloc", such as the GC or
// the fail fast itself.
static const size_t NATIVE_STACK_RESERVE_SIZE = 64 * 1024;

#ifndef HOST_64BIT
// Where the native stack becomes insufficient for "RuntimeHelpers.EnsureSufficientExecutionStack": twice the reserve
// above the end of the stack, so that the exception can be thrown and caught before generated code fails fast. The
// managed code only keeps 64 KB free on 32 bit targets, no more than the reserve of a stack of 256 KB or larger. On
// 64 bit targets, it keeps 128 KB free.
static LLVM_RUNTIME_THREAD_LOCAL void* t_sufficientNativeStackLimit = nullptr;
#endif

// What "RuntimeHelpers.EnsureSufficientExecutionStack" keeps free on the shadow stack.
static const size_t SUFFICIENT_SHADOW_STACK_SIZE = 64 * 1024;

#ifndef HOST_WASM
void InitializeLlvmExceptionStack();
void DestroyLlvmExceptionStack();

// A no-access region beyond the shadow stack. A method whose frame is small does not compare against the
// limit: it stores to the end of its frame (see "emitShadowStackOverflowCheck" in the JIT), which faults in
// this region once the frame no longer fits. The region is larger than the biggest frame that relies on it,
// and "IsStackFault" in "HardwareExceptions.cpp" reports a fault in it as a stack overflow.
#if defined(TARGET_EMBEDDED) && !defined(TARGET_SWITCH)
// The consoles compile managed code for a target without guard pages, which checks every frame against the limit
// (see "ShadowStackGuardPage" in the JIT), and most of them cannot protect a page of their flat memory window. The
// region would only take 64 KiB of the window per thread.
static const size_t SHADOW_STACK_PROBE_GUARD_SIZE = 0;
#else
static const size_t SHADOW_STACK_PROBE_GUARD_SIZE = 64 * 1024;
#endif

#ifdef TARGET_OSX
// Precedes the shadow stack at the start of its mapping, see ShadowStackHeader.h.
struct ShadowStackHeader
{
    Thread* m_pThread;
    InlinedThreadStaticRoot m_threadStaticRoot;
    void* m_pShadowStackLimit;
    void* m_pNativeStackLimit;
};

static_assert(OFFSETOF__ShadowStackHeader__m_pThread == offsetof(ShadowStackHeader, m_pThread));
static_assert(OFFSETOF__ShadowStackHeader__m_threadStaticRoot == offsetof(ShadowStackHeader, m_threadStaticRoot));
static_assert(OFFSETOF__ShadowStackHeader__m_pShadowStackLimit == offsetof(ShadowStackHeader, m_pShadowStackLimit));
static_assert(OFFSETOF__ShadowStackHeader__m_pNativeStackLimit == offsetof(ShadowStackHeader, m_pNativeStackLimit));

static const size_t SHADOW_STACK_HEADER_SIZE = sizeof(ShadowStackHeader);
static_assert(SHADOW_STACK_HEADER_SIZE % 16 == 0, "The header must keep the alignment of the shadow stack");
#else
static const size_t SHADOW_STACK_HEADER_SIZE = 0;
#endif

// Leave the no-access region beyond the space reserved for writes that may precede the
// JIT's overflow check. The stack of a thread created by native code need not be
// page sized, so round up before placing the guard region.
static size_t GetShadowStackMappingSize(size_t stackSize)
{
    size_t pageSize = OS_PAGE_SIZE;
    if (stackSize > SIZE_MAX - 2 * SHADOW_STACK_PROBE_GUARD_SIZE)
    {
        RhFailFast();
    }
    return ALIGN_UP(SHADOW_STACK_HEADER_SIZE + stackSize, pageSize) + SHADOW_STACK_PROBE_GUARD_SIZE;
}

// Map the header, the shadow stack and the no-access region beyond it as zeroed, writable memory.
static uint8_t* MapShadowStack(size_t mappingSize)
{
#ifdef TARGET_OSX
    vm_address_t address = 0;
    kern_return_t result = vm_map(mach_task_self(), &address, mappingSize, SHADOW_STACK_MAPPING_ALIGNMENT - 1,
                                  VM_FLAGS_ANYWHERE, MEMORY_OBJECT_NULL, 0, FALSE, VM_PROT_READ | VM_PROT_WRITE,
                                  VM_PROT_READ | VM_PROT_WRITE, VM_INHERIT_DEFAULT);
    return result == KERN_SUCCESS ? (uint8_t*)address : nullptr;
#else
    return (uint8_t*)PalVirtualAlloc(mappingSize, PAGE_READWRITE);
#endif
}
#endif

// The size of the shadow stack for a native stack of this size, without the header and the no-access region.
size_t GetShadowStackSize(size_t nativeSize)
{
#ifdef NAOT_EMBEDDED_SHADOW_STACK_SIZE_KB
    constexpr size_t cap = NAOT_EMBEDDED_SHADOW_STACK_SIZE_KB * 1024;
    return nativeSize < cap ? nativeSize : cap;
#elif defined(TARGET_OSX)
    // The mapping has to be smaller than its alignment. This only limits the shadow stack of a thread with a native
    // stack of more than 2 GiB, which does not occur in practice. The header takes its space from the stack, so that
    // the end of the stack stays at a page boundary.
    constexpr size_t cap = SHADOW_STACK_MAPPING_ALIGNMENT / 2;
    return (nativeSize < cap ? nativeSize : cap) - SHADOW_STACK_HEADER_SIZE;
#else
    return nativeSize;
#endif
}

// By default match the shadow stack to the native stack size. Native targets also
// reserve a guard page. Both m_pStackLow and m_pStackHigh must already be set.
//
void Thread::InitializeShadowStack()
{
    size_t nativeSize = (uint8_t*)m_pStackHigh - (uint8_t*)m_pStackLow;
    size_t stackSize = GetShadowStackSize(nativeSize);

#ifdef HOST_WASM
    m_pShadowStackBottom = new (nothrow) uint8_t[stackSize];
    if (m_pShadowStackBottom == nullptr)
#else
    InitializeLlvmExceptionStack();
    size_t mappingSize = GetShadowStackMappingSize(stackSize);
    uint8_t* mapping = MapShadowStack(mappingSize);
    if (mapping == nullptr ||
        (SHADOW_STACK_PROBE_GUARD_SIZE != 0 &&
         !PalVirtualProtect(mapping + mappingSize - SHADOW_STACK_PROBE_GUARD_SIZE,
                            SHADOW_STACK_PROBE_GUARD_SIZE, PAGE_NOACCESS)))
#endif
    {
        RhFailFast();
    }
#ifndef HOST_WASM
    m_pShadowStackBottom = mapping + SHADOW_STACK_HEADER_SIZE;
#endif

    // Keep most of a small stack usable, even if that makes the guard and reserve too small to be fully safe.
    size_t maxReservedSize = stackSize / 4;
    size_t shadowStackGuardSize = SHADOW_STACK_GUARD_SIZE < maxReservedSize ? SHADOW_STACK_GUARD_SIZE : maxReservedSize;
    size_t nativeStackReserveSize = NATIVE_STACK_RESERVE_SIZE < nativeSize / 4 ? NATIVE_STACK_RESERVE_SIZE : nativeSize / 4;
    RhpShadowStackLimit = m_pShadowStackBottom + stackSize - shadowStackGuardSize;
    RhpNativeStackLimit = (uint8_t*)m_pStackLow + nativeStackReserveSize;
#ifndef HOST_64BIT
    t_sufficientNativeStackLimit = (uint8_t*)RhpNativeStackLimit + nativeStackReserveSize;
#endif
#ifdef TARGET_OSX
    // The root of the thread statics is zero already.
    ShadowStackHeader* header = (ShadowStackHeader*)mapping;
    header->m_pThread = this;
    header->m_pShadowStackLimit = RhpShadowStackLimit;
    header->m_pNativeStackLimit = RhpNativeStackLimit;
#endif
}

#ifndef HOST_WASM
// WASM frees its shadow stack in "Thread::Destroy".
void Thread::DestroyShadowStack()
{
    DestroyLlvmExceptionStack();
    size_t nativeSize = (uint8_t*)m_pStackHigh - (uint8_t*)m_pStackLow;
    size_t stackSize = GetShadowStackSize(nativeSize);
    PalVirtualFree(m_pShadowStackBottom - SHADOW_STACK_HEADER_SIZE, GetShadowStackMappingSize(stackSize));
    m_pShadowStackBottom = nullptr;
}
#endif // !HOST_WASM

extern "C" NOINLINE void F_CALL_CONV RhpFailFastForStackOverflow()
{
    PalPrintFatalError("\nProcess is terminating due to StackOverflowException.\n");
    RhFailFast();
}

#ifdef HOST_WASM
// Called in the prolog of managed methods with native frames, see "emitNativeFrameOverflowCheck" in the LLVM JIT.
// The caller has already moved the native stack pointer to the end of its frame, and this function has no frame
// of its own, so its frame address is the caller's stack pointer. A single call keeps the code of each caller
// small. Before a thread is attached, the limit is null and the check passes.
extern "C" NOINLINE void RhpCheckNativeStack()
{
    if ((uint8_t*)__builtin_frame_address(0) < (uint8_t*)RhpNativeStackLimit)
    {
        RhpFailFastForStackOverflow();
    }
}

// Called in the prolog of managed methods that are optimized for size, with the end of their shadow frame. See
// "emitShadowStackOverflowCheck" in the LLVM JIT.
extern "C" NOINLINE void RhpCheckShadowStack(void* pFrameEnd)
{
    if ((uint8_t*)pFrameEnd > (uint8_t*)RhpShadowStackLimit)
    {
        RhpFailFastForStackOverflow();
    }
}
#endif // HOST_WASM

// Whether both stacks have enough room left for "RuntimeHelpers.EnsureSufficientExecutionStack". The managed code
// also compares the native stack with its end, which is enough on 64 bit targets.
FCIMPL0(FC_BOOL_RET, RhpHasSufficientExecutionStack)
{
#ifndef HOST_64BIT
    // The argument is on the native stack once its address is taken.
    if ((uint8_t*)&pShadowStack < (uint8_t*)t_sufficientNativeStackLimit)
    {
        FC_RETURN_BOOL(false);
    }
#endif

    // "pShadowStack" is the shadow stack of the managed caller's callees. On native targets, frames that rely on
    // the guard page instead of a check may leave it in the guard zone above the limit.
    if ((uint8_t*)pShadowStack > (uint8_t*)RhpShadowStackLimit)
    {
        FC_RETURN_BOOL(false);
    }
    size_t remaining = (uint8_t*)RhpShadowStackLimit - (uint8_t*)pShadowStack;
    FC_RETURN_BOOL(remaining >= SUFFICIENT_SHADOW_STACK_SIZE);
}
FCIMPLEND
