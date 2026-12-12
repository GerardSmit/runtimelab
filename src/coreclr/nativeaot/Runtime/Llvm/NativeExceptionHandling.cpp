// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "CommonTypes.h"
#include "CommonMacros.h"

// Managed filters and catch selection run before the physical unwind. The native
// exception carries no object references. Each landing pad consumes it before
// entering managed code, so a finally can itself throw or trigger a collection.
#ifdef HOST_WINDOWS
static constexpr DWORD ManagedExceptionCode = 0xe0444c4d;

EXTERN_C LONG RhpLlvmExceptionFilter(EXCEPTION_POINTERS* pointers, void*)
{
    return pointers->ExceptionRecord->ExceptionCode == ManagedExceptionCode
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH;
}
#else
// The Itanium landing pad matches the typeinfo for this type, not a catch-all.
struct LlvmManagedException {};
extern "C" void* __cxa_begin_catch(void*) noexcept;
extern "C" void __cxa_end_catch();

EXTERN_C void RhpLlvmEndCatch(void* exception)
{
    __cxa_begin_catch(exception);
    __cxa_end_catch();
}
#endif

EXTERN_C void RhpLlvmResumeException()
{
#ifdef HOST_WINDOWS
    RaiseException(ManagedExceptionCode, EXCEPTION_NONCONTINUABLE, 0, nullptr);
#else
    throw LlvmManagedException{};
#endif
}

FCIMPL0(void, RhpThrowNativeException)
{
    RhpLlvmResumeException();
}
FCIMPLEND

FCIMPL0(void, RhpReleaseNativeException)
{
    // The landing pad has already released the native exception.
}
FCIMPLEND
