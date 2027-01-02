// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The part of System.Native that the managed libraries use on the embedded platforms, on newlib and the SDK of the
// embedded platform. Everything else is missing, so that an unsupported API fails to link instead of failing at run
// time.

#include "pal_datetime.h"
#include "pal_environment.h"
#include "pal_log.h"
#include "pal_memory.h"
#include "pal_random.h"
#include "pal_threading.h"
#include "pal_time.h"

#ifdef TARGET_WIIU
#include <coreinit/event.h>
#endif
#include <errno.h>
#include <pthread.h>
#ifdef TARGET_HORIZON
#include <3ds/thread.h>
#include <3ds/synchronization.h>
#ifdef NAOT_EMBEDDED_MULTICORE
#include <minipal/embedded/horizon/horizonbarrier.h>
#endif
#endif
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/time.h>
#include <time.h>

#include <minipal/random.h>
#include <minipal/time.h>

#include "embeddedmemory.h"
#include "embeddedplatform.h"
#include "embeddedthread.h"

// pal_errno.h and pal_io.h need headers that newlib does not have.
PALEXPORT int32_t SystemNative_GetErrNo(void);
PALEXPORT void SystemNative_SetErrNo(int32_t errorCode);
PALEXPORT void* SystemNative_MMap(void* address, uint64_t length, int32_t protection, int32_t flags, intptr_t fd, int64_t offset);
PALEXPORT int32_t SystemNative_MUnmap(void* address, uint64_t length);
PALEXPORT int32_t SystemNative_MProtect(void* address, uint64_t length, int32_t protection);

// The values of PAL_PROT_* and PAL_MAP_* in pal_io.h.
enum
{
    PAL_PROT_NONE = 0,
    PAL_PROT_READ = 1,
    PAL_PROT_WRITE = 2,
    PAL_MAP_PRIVATE = 0x02,
    PAL_MAP_ANONYMOUS = 0x10,
};

int32_t SystemNative_GetErrNo(void)
{
    return errno;
}

void SystemNative_SetErrNo(int32_t errorCode)
{
    errno = errorCode;
}

char* SystemNative_GetEnv(const char* variable)
{
    return getenv(variable);
}

static void Log(FILE* stream, uint8_t* buffer, int32_t length)
{
    fwrite(buffer, 1, (size_t)length, stream);
    fflush(stream);
    // The standard streams go nowhere unless the host opened a console or a debugger is attached.
    EmbeddedPlatformDebugOutput((const char*)buffer, (size_t)length);
}

void SystemNative_Log(uint8_t* buffer, int32_t length)
{
    Log(stdout, buffer, length);
}

void SystemNative_LogError(uint8_t* buffer, int32_t length)
{
    Log(stderr, buffer, length);
}

void* SystemNative_Calloc(uintptr_t num, uintptr_t size)
{
    return calloc(num, size);
}

void* SystemNative_Malloc(uintptr_t size)
{
    return malloc(size);
}

void SystemNative_Free(void* ptr)
{
    free(ptr);
}

void* SystemNative_AlignedAlloc(uintptr_t alignment, uintptr_t size)
{
    return aligned_alloc(alignment, size);
}

void SystemNative_AlignedFree(void* ptr)
{
    free(ptr);
}

void SystemNative_GetNonCryptographicallySecureRandomBytes(uint8_t* buffer, int32_t bufferLength)
{
    minipal_get_non_cryptographically_secure_random_bytes(buffer, bufferLength);
}

// RandomNumberGenerator (through the browser build of System.Security.Cryptography, eng/embedded/build-embedded-sdk.sh)
// and Guid.NewGuid. An exception to the rule above: it is here on every embedded platform, also where minipal has no
// secure random source, since libraries reference it on paths that games rarely take
// (System.Text.Json seeds its own Marvin hash with it). There it fails at run time, and the caller throws
// CryptographicException.
#ifdef TARGET_HORIZON
int32_t EmbeddedSecureRandomBytes(uint8_t* buffer, int32_t bufferLength); // pal_horizon.c
#else
#define EmbeddedSecureRandomBytes minipal_get_cryptographically_secure_random_bytes
#endif
int32_t SystemNative_GetCryptographicallySecureRandomBytes(uint8_t* buffer, int32_t bufferLength)
{
    return EmbeddedSecureRandomBytes(buffer, bufferLength);
}

int64_t SystemNative_GetTimestamp(void)
{
    return minipal_hires_ticks();
}

int64_t SystemNative_GetLowResolutionTimestamp(void)
{
    return minipal_lowres_ticks();
}

// DateTime.UtcNow: ticks of 100 ns since the Unix epoch.
int64_t SystemNative_GetSystemTimeAsTicks(void)
{
    struct timeval time;
    if (gettimeofday(&time, NULL) != 0)
    {
        return 0;
    }
    return (int64_t)time.tv_sec * 10000000 + (int64_t)time.tv_usec * 10;
}

// TODO-LLVM: serves the GC, PAL and System.Native from a fixed memory window instead of reserved virtual memory; remove
//   once the GC OS interface supports platforms without virtual memory. See issue #430.
// Only anonymous private memory is supported. It comes from the heap window that the runtime manages, where
// inaccessible memory is memory that is not committed, so an accessible range cannot become inaccessible.
void* SystemNative_MMap(void* address, uint64_t length, int32_t protection, int32_t flags, intptr_t fd, int64_t offset)
{
    (void)address; // A hint without MAP_FIXED.

    if (flags != (PAL_MAP_PRIVATE | PAL_MAP_ANONYMOUS) || fd != -1 || offset != 0 ||
        (protection != PAL_PROT_NONE && protection != (PAL_PROT_READ | PAL_PROT_WRITE)))
    {
        errno = ENOTSUP;
        return NULL;
    }

    if (length > SIZE_MAX)
    {
        errno = ERANGE;
        return NULL;
    }

    if (length == 0)
    {
        errno = EINVAL;
        return NULL;
    }

    void* memory = EmbeddedReserveMemory((size_t)length, 0);
    if (memory == NULL || (protection != PAL_PROT_NONE && !EmbeddedCommitMemory(memory, (size_t)length)))
    {
        if (memory != NULL)
        {
            EmbeddedReleaseMemory(memory, (size_t)length);
        }
        errno = ENOMEM;
        return NULL;
    }

    return memory;
}

int32_t SystemNative_MUnmap(void* address, uint64_t length)
{
    if (length > SIZE_MAX)
    {
        errno = ERANGE;
        return -1;
    }

    if (!EmbeddedReleaseMemory(address, (size_t)length))
    {
        errno = EINVAL;
        return -1;
    }
    return 0;
}

int32_t SystemNative_MProtect(void* address, uint64_t length, int32_t protection)
{
    if (protection != (PAL_PROT_READ | PAL_PROT_WRITE))
    {
        errno = ENOTSUP;
        return -1;
    }

    if (length > SIZE_MAX)
    {
        errno = ERANGE;
        return -1;
    }

    if (!EmbeddedCommitMemory(address, (size_t)length))
    {
        errno = ENOMEM;
        return -1;
    }
    return 0;
}

// Calico immediately expires finite pthread waits. WUT arms an alarm before
// entering OSWaitCond, so a short deadline can fire before the thread queues.
// Register a stack waiter under the caller's lock to retain even a short pulse.
// TODO-LLVM: emulates timed condition waits with a registered waiter; remove once Calico and WUT timed
// condition waits work. See issue #461.
#if defined(TARGET_NDS) || defined(TARGET_WIIU)
#define EMBEDDED_TIMED_WAIT

typedef struct TimedWaiter
{
    struct TimedWaiter* Next;
    const void* Key;
#ifdef TARGET_WIIU
    OSEvent Event;
#endif
} TimedWaiter;

static int EmbeddedTimedWait(TimedWaiter** head, const void* key, pthread_mutex_t* mutex, int32_t milliseconds)
{
    if (milliseconds <= 0)
        return 0;
    int64_t end = minipal_lowres_ticks() + milliseconds;
    TimedWaiter waiter = { .Next = *head, .Key = key };
#ifdef TARGET_WIIU
    OSInitEvent(&waiter.Event, false, OS_EVENT_MODE_AUTO);
#endif
    *head = &waiter;
    while (waiter.Key != NULL)
    {
        int64_t remaining = end - minipal_lowres_ticks();
        if (remaining <= 0)
            break;
        pthread_mutex_unlock(mutex);
#ifdef TARGET_WIIU
        // The event retains signals between unlocking and waiting. Recheck
        // the deadline under the lock since the OS may wake us early.
        OSWaitEventWithTimeout(&waiter.Event, remaining * 1000000);
#else
        EmbeddedPlatformSleep(1);
#endif
        pthread_mutex_lock(mutex);
    }
    while (*head != &waiter)
        head = &(*head)->Next;
    *head = waiter.Next;
    return waiter.Key == NULL;
}

static bool WakeTimedWaiter(TimedWaiter* waiter, const void* key)
{
    for (; waiter; waiter = waiter->Next)
    {
        if (waiter->Key == key)
        {
            waiter->Key = NULL;
#ifdef TARGET_WIIU
            OSSignalEvent(&waiter->Event);
#endif
            return true;
        }
    }
    return false;
}
#endif

struct LowLevelMonitor
{
#ifdef EMBEDDED_TIMED_WAIT
    TimedWaiter* Timed;
#endif
    pthread_mutex_t Mutex;
    pthread_cond_t Condition;
};

// The clock of the condition. Where pthread_condattr_setclock is missing, or takes the deadlines on CLOCK_REALTIME
// whatever it was given (pthread-embedded), the condition waits on CLOCK_REALTIME. The runtime's events do the same
// (see PalUnix.cpp), and CMake passes HAVE_PTHREAD_CONDATTR_SETCLOCK.
#if HAVE_PTHREAD_CONDATTR_SETCLOCK
static const clockid_t MonitorClock = CLOCK_MONOTONIC;
#elif !defined(EMBEDDED_TIMED_WAIT)
static const clockid_t MonitorClock = CLOCK_REALTIME;
#endif

LowLevelMonitor* SystemNative_LowLevelMonitor_Create(void)
{
    LowLevelMonitor* monitor = (LowLevelMonitor*)malloc(sizeof(LowLevelMonitor));
    if (monitor == NULL)
    {
        return NULL;
    }

#ifdef EMBEDDED_TIMED_WAIT
    monitor->Timed = NULL;
#endif
    pthread_condattr_t conditionAttributes;
    if (pthread_mutex_init(&monitor->Mutex, NULL) != 0)
    {
        free(monitor);
        return NULL;
    }

    pthread_condattr_init(&conditionAttributes);
    int error = 0;
#if HAVE_PTHREAD_CONDATTR_SETCLOCK
    error = pthread_condattr_setclock(&conditionAttributes, MonitorClock);
#endif
    if (error == 0)
    {
        error = pthread_cond_init(&monitor->Condition, &conditionAttributes);
    }
    pthread_condattr_destroy(&conditionAttributes);
    if (error != 0)
    {
        pthread_mutex_destroy(&monitor->Mutex);
        free(monitor);
        return NULL;
    }

    return monitor;
}

void SystemNative_LowLevelMonitor_Destroy(LowLevelMonitor* monitor)
{
    pthread_cond_destroy(&monitor->Condition);
    pthread_mutex_destroy(&monitor->Mutex);
    free(monitor);
}

void SystemNative_LowLevelMonitor_Acquire(LowLevelMonitor* monitor)
{
    pthread_mutex_lock(&monitor->Mutex);
}

void SystemNative_LowLevelMonitor_Release(LowLevelMonitor* monitor)
{
    pthread_mutex_unlock(&monitor->Mutex);
}

void SystemNative_LowLevelMonitor_Wait(LowLevelMonitor* monitor)
{
    pthread_cond_wait(&monitor->Condition, &monitor->Mutex);
}

#ifndef EMBEDDED_TIMED_WAIT
// pthread_cond_timedwait takes an absolute time on the clock of the condition.
static struct timespec Deadline(clockid_t clock, int32_t timeoutMilliseconds)
{
    struct timespec deadline;
    clock_gettime(clock, &deadline);
    uint64_t nanoseconds = (uint64_t)timeoutMilliseconds * 1000 * 1000 + (uint64_t)deadline.tv_nsec;
    deadline.tv_sec += nanoseconds / (1000 * 1000 * 1000);
    deadline.tv_nsec = nanoseconds % (1000 * 1000 * 1000);
    return deadline;
}
#endif

int32_t SystemNative_LowLevelMonitor_TimedWait(LowLevelMonitor* monitor, int32_t timeoutMilliseconds)
{
#ifdef EMBEDDED_TIMED_WAIT
    return EmbeddedTimedWait(&monitor->Timed, monitor, &monitor->Mutex, timeoutMilliseconds);
#else
    struct timespec deadline = Deadline(MonitorClock, timeoutMilliseconds);
    return pthread_cond_timedwait(&monitor->Condition, &monitor->Mutex, &deadline) == 0;
#endif
}

void SystemNative_LowLevelMonitor_Signal_Release(LowLevelMonitor* monitor)
{
#ifdef EMBEDDED_TIMED_WAIT
    if (!WakeTimedWaiter(monitor->Timed, monitor))
#endif
        pthread_cond_signal(&monitor->Condition);
    pthread_mutex_unlock(&monitor->Mutex);
}

#ifdef TARGET_HORIZON
// NAOT-LLVM: A broadcast on libctru's shared condition can wake unrelated
// workers while the requested worker stays asleep. Give each wait its own
// sticky event. The lock protects registration and the stack record's lifetime.
typedef struct HorizonWaiter
{
    struct HorizonWaiter* Next;
    int32_t* Address;
    LightEvent Event;
} HorizonWaiter;

static pthread_mutex_t s_futexLock = PTHREAD_MUTEX_INITIALIZER;
static HorizonWaiter* s_waiters;

int32_t SystemNative_LowLevelFutex_WaitOnAddressTimeout(int32_t* address, int32_t comparand, int32_t timeoutMilliseconds)
{
    HorizonWaiter waiter;
    LightEvent_Init(&waiter.Event, RESET_STICKY);
    pthread_mutex_lock(&s_futexLock);
    if (__atomic_load_n(address, __ATOMIC_SEQ_CST) != comparand)
    {
        pthread_mutex_unlock(&s_futexLock);
        return 1;
    }
    waiter.Address = address;
    waiter.Next = s_waiters;
    s_waiters = &waiter;
    pthread_mutex_unlock(&s_futexLock);

    if (timeoutMilliseconds < 0)
        LightEvent_Wait(&waiter.Event);
    else
        LightEvent_WaitTimeout(&waiter.Event, (int64_t)timeoutMilliseconds * 1000000);

    pthread_mutex_lock(&s_futexLock);
    HorizonWaiter** link = &s_waiters;
    while (*link != &waiter)
        link = &(*link)->Next;
    *link = waiter.Next;
    int32_t signaled = waiter.Address == NULL;
    pthread_mutex_unlock(&s_futexLock);
    return signaled;
}

void SystemNative_LowLevelFutex_WaitOnAddress(int32_t* address, int32_t comparand)
{
    SystemNative_LowLevelFutex_WaitOnAddressTimeout(address, comparand, -1);
}

void SystemNative_LowLevelFutex_WakeByAddressSingle(int32_t* address)
{
    pthread_mutex_lock(&s_futexLock);
    for (HorizonWaiter* waiter = s_waiters; waiter; waiter = waiter->Next)
    {
        if (waiter->Address == address)
        {
            waiter->Address = NULL;
            LightEvent_Signal(&waiter->Event);
            break;
        }
    }
    pthread_mutex_unlock(&s_futexLock);
}
#else
// Other embedded platforms share one condition. A waiter checks the value
// under the same lock as the waker. Callers handle spurious wakes.
static pthread_mutex_t s_futexLock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t s_futexCondition = PTHREAD_COND_INITIALIZER;
#ifdef EMBEDDED_TIMED_WAIT
static TimedWaiter* s_timedFutexes;
#endif

void SystemNative_LowLevelFutex_WaitOnAddress(int32_t* address, int32_t comparand)
{
    pthread_mutex_lock(&s_futexLock);
    if (__atomic_load_n(address, __ATOMIC_SEQ_CST) == comparand)
    {
        pthread_cond_wait(&s_futexCondition, &s_futexLock);
    }
    pthread_mutex_unlock(&s_futexLock);
}

int32_t SystemNative_LowLevelFutex_WaitOnAddressTimeout(int32_t* address, int32_t comparand, int32_t timeoutMilliseconds)
{
#ifdef EMBEDDED_TIMED_WAIT
    pthread_mutex_lock(&s_futexLock);
    int woke = __atomic_load_n(address, __ATOMIC_SEQ_CST) != comparand ||
        EmbeddedTimedWait(&s_timedFutexes, address, &s_futexLock, timeoutMilliseconds);
    pthread_mutex_unlock(&s_futexLock);
    return woke;
#else
    // PTHREAD_COND_INITIALIZER waits on CLOCK_REALTIME.
    struct timespec deadline = Deadline(CLOCK_REALTIME, timeoutMilliseconds);
    int error = 0;
    pthread_mutex_lock(&s_futexLock);
    if (__atomic_load_n(address, __ATOMIC_SEQ_CST) == comparand)
    {
        error = pthread_cond_timedwait(&s_futexCondition, &s_futexLock, &deadline);
    }
    pthread_mutex_unlock(&s_futexLock);
    // Like the Linux one, only a timeout is not a wake.
    return error != ETIMEDOUT;
#endif
}

void SystemNative_LowLevelFutex_WakeByAddressSingle(int32_t* address)
{
    (void)address;
    pthread_mutex_lock(&s_futexLock);
#ifdef EMBEDDED_TIMED_WAIT
    if (!WakeTimedWaiter(s_timedFutexes, address))
#endif
        pthread_cond_broadcast(&s_futexCondition);
    pthread_mutex_unlock(&s_futexLock);
}

#endif

typedef struct ThreadStart
{
    void* (*StartAddress)(void*);
    void* Parameter;
    size_t StackSize;
} ThreadStart;

// TODO-LLVM: detaches threads from a start trampoline because the C library never runs thread-local destructors; remove
//   once the PAL has a thread-exit notification that does not need them. See issue #429.
// The start routine of the threads that System.Native creates. Every managed thread and every thread of the
// thread pool starts here, and the runtime detaches it when it returns (see PalEmbeddedDetachCurrentThread), so
// that the GC does not walk a thread that no longer exists. The runtime also learns the stack that the thread asked
// for, for the embedded platforms that cannot ask their system for its bounds.
static void* StartThread(void* argument)
{
    ThreadStart start = *(ThreadStart*)argument;
    free(argument);

    PalEmbeddedThreadStarted(start.StackSize);

    void* result = start.StartAddress(start.Parameter);
    PalEmbeddedDetachCurrentThread();
    return result;
}

#ifdef TARGET_HORIZON
static void StartHorizonThread(void* argument)
{
    StartThread(argument);
}
#endif

int32_t SystemNative_CreateThread(uintptr_t stackSize, void* (*startAddress)(void*), void* parameter)
{
    ThreadStart* start = (ThreadStart*)malloc(sizeof(ThreadStart));
    if (start == NULL)
    {
        return 0;
    }
#ifdef NAOT_EMBEDDED_THREAD_STACK_SIZE_KB
    if (stackSize == 0)
        stackSize = NAOT_EMBEDDED_THREAD_STACK_SIZE_KB * 1024;
#endif
    // See EMBEDDED_STACK_SIZE_GRANULARITY.
    stackSize = ((stackSize != 0 ? stackSize : EMBEDDED_DEFAULT_STACK_SIZE) + EMBEDDED_STACK_SIZE_GRANULARITY - 1) &
        ~(uintptr_t)(EMBEDDED_STACK_SIZE_GRANULARITY - 1);
    start->StartAddress = startAddress;
    start->Parameter = parameter;
    start->StackSize = stackSize;

#ifdef TARGET_HORIZON
    // TODO-LLVM: creates threads through libctru instead of pthread_create; remove once the thread-exit
    // workaround no longer needs detached threads. See issue #429.
    // libctru's pthread shim ignores PTHREAD_CREATE_DETACHED. Ask libctru
    // directly so each exiting thread releases its handle and native stack.
    // Use the creator's priority so a busy producer does not starve its workers.
    int32_t priority;
    if (R_FAILED(svcGetThreadPriority(&priority, CUR_THREAD_HANDLE)))
        priority = 0x3f;
    int cpu = 0;
#ifdef NAOT_EMBEDDED_MULTICORE
    static unsigned nextCpu;
    if (minipal_horizon_multicore())
        cpu = (__atomic_add_fetch(&nextCpu, 1, __ATOMIC_RELAXED) & 1) * 2;
#endif
    for (int attempt = 0; attempt < 32; attempt++)
    {
        if (threadCreate(StartHorizonThread, start, stackSize, priority, cpu, true))
            return 1;
        EmbeddedPlatformYield();
    }
    free(start);
    return 0;
#else
    pthread_attr_t attributes;
    if (pthread_attr_init(&attributes) != 0)
    {
        free(start);
        return 0;
    }

    pthread_attr_setdetachstate(&attributes, PTHREAD_CREATE_DETACHED);
    int error = pthread_attr_setstacksize(&attributes, stackSize);
    pthread_t thread;
    if (error == 0)
    {
        error = pthread_create(&thread, &attributes, StartThread, start);
    }
    pthread_attr_destroy(&attributes);
    if (error != 0)
    {
        free(start);
    }
    else
    {
        PalEmbeddedThreadCreated(thread);
    }
    return error == 0;
#endif
}

double SystemNative_GetCpuUtilization(ProcessCpuInformation* previousCpuInfo)
{
    // The embedded platforms report no CPU time of a process, so the thread pool sees an idle CPU.
    (void)previousCpuInfo;
    return 0;
}

int32_t SystemNative_SchedGetCpu(void)
{
    return (int32_t)EmbeddedPlatformCurrentProcessor();
}

void SystemNative_Abort(void)
{
    abort();
}
