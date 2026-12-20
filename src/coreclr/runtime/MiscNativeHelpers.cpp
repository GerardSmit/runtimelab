// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "MiscNativeHelpers.h"
#include <minipal/cpuid.h>
#include <minipal/memorybarrierprocesswide.h>

#if defined(TARGET_X86) || defined(TARGET_AMD64)
extern "C" void QCALLTYPE X86Base_CpuId(int cpuInfo[4], int functionId, int subFunctionId)
{
    __cpuidex(cpuInfo, functionId, subFunctionId);
}
#endif // defined(TARGET_X86) || defined(TARGET_AMD64)

#ifdef FEATURE_WASM_MANAGED_THREADS
// NAOT-LLVM: WebAssembly cannot interrupt other threads, see nativeaot/Runtime/wasm/ProcessWideBarrier.cpp.
void MemoryBarrierProcessWideAtGcPolls();
#endif // FEATURE_WASM_MANAGED_THREADS

extern "C" void QCALLTYPE Interlocked_MemoryBarrierProcessWide()
{
#ifdef FEATURE_WASM_MANAGED_THREADS
    MemoryBarrierProcessWideAtGcPolls(); // NAOT-LLVM
#else
    minipal_memory_barrier_process_wide();
#endif // FEATURE_WASM_MANAGED_THREADS
}
