// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Tests of System.Native for the embedded platforms (src/native/libs/System.Native/embedded/pal_embedded.c).

#include <errno.h>
#include <pthread.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>

#include "pal_threading.h"

#include "embeddedthread.h"

static int s_failures;

#define CHECK(condition) \
    do { if (!(condition)) { fprintf(stderr, "%s:%d: check failed: %s\n", __FILE__, __LINE__, #condition); s_failures++; } } while (0)

// The fake runtime: a thread is "attached" while its start routine runs, and must be detached on that same
// thread once the routine returns.
static _Thread_local int t_state; // 0: not started, 1: running managed code, 2: returned
static _Thread_local size_t t_stackSize; // what PalEmbeddedThreadStarted was told
static int s_detached;
static int s_detachedOnWrongThread;
static pthread_mutex_t s_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t s_allDetached = PTHREAD_COND_INITIALIZER;

void PalEmbeddedThreadStarted(size_t stackSize)
{
    t_stackSize = stackSize;
}

void PalEmbeddedThreadCreated(pthread_t thread)
{
    (void)thread;
}

void PalEmbeddedDetachCurrentThread(void)
{
    pthread_mutex_lock(&s_lock);
    if (t_state != 2)
    {
        s_detachedOnWrongThread++;
    }
    s_detached++;
    pthread_cond_broadcast(&s_allDetached);
    pthread_mutex_unlock(&s_lock);
}

static void* ManagedThreadStart(void* parameter)
{
    t_state = 1;
    CHECK(parameter == (void*)&s_detached);
    // The default size, the given size, or the given size rounded up to a multiple of 16 bytes.
    CHECK(t_stackSize == EMBEDDED_DEFAULT_STACK_SIZE || t_stackSize == 64 * 1024 || t_stackSize == 1000016);
    t_state = 2;
    return NULL;
}

static int64_t NowMilliseconds(void)
{
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000 + now.tv_nsec / 1000000;
}

// Threads that System.Native starts are detached from the runtime when they return.
static void ThreadsAreDetachedWhenTheyReturn(void)
{
    const int threadCount = 301;
    for (int i = 0; i < threadCount - 1; i++)
    {
        CHECK(SystemNative_CreateThread(i % 2 == 0 ? 0 : 64 * 1024, ManagedThreadStart, &s_detached));
    }
    CHECK(SystemNative_CreateThread(1000001, ManagedThreadStart, &s_detached));

    struct timespec deadline;
    clock_gettime(CLOCK_REALTIME, &deadline);
    deadline.tv_sec += 30;

    pthread_mutex_lock(&s_lock);
    while (s_detached < threadCount)
    {
        if (pthread_cond_timedwait(&s_allDetached, &s_lock, &deadline) == ETIMEDOUT)
        {
            break;
        }
    }
    CHECK(s_detached == threadCount);
    CHECK(s_detachedOnWrongThread == 0);
    pthread_mutex_unlock(&s_lock);
}

// A finite wait on an unsignaled monitor lasts about as long as asked, on the clock of the condition.
static void MonitorTimedWaitTimesOut(void)
{
    LowLevelMonitor* monitor = SystemNative_LowLevelMonitor_Create();
    CHECK(monitor != NULL);
    if (monitor == NULL)
    {
        return;
    }

    SystemNative_LowLevelMonitor_Acquire(monitor);
    int64_t start = NowMilliseconds();
    CHECK(!SystemNative_LowLevelMonitor_TimedWait(monitor, 0));
    int32_t signaled = SystemNative_LowLevelMonitor_TimedWait(monitor, 100);
    int64_t elapsed = NowMilliseconds() - start;
    SystemNative_LowLevelMonitor_Release(monitor);
    SystemNative_LowLevelMonitor_Destroy(monitor);

    // With a deadline on another clock than the condition's, the wait ends at once or far too late.
    CHECK(!signaled);
    CHECK(elapsed >= 90);
    CHECK(elapsed < 5000);
}

static void FutexTimedWaitTimesOut(void)
{
    int32_t value = 1;
    int64_t start = NowMilliseconds();
    CHECK(!SystemNative_LowLevelFutex_WaitOnAddressTimeout(&value, 1, 0));
    int32_t woken = SystemNative_LowLevelFutex_WaitOnAddressTimeout(&value, 1, 100);
    int64_t elapsed = NowMilliseconds() - start;

    CHECK(!woken);
    CHECK(elapsed >= 90);
    CHECK(elapsed < 5000);

    // A value that differs returns at once.
    start = NowMilliseconds();
    woken = SystemNative_LowLevelFutex_WaitOnAddressTimeout(&value, 0, 5000);
    CHECK(woken);
    CHECK(NowMilliseconds() - start < 1000);
}

// A pulse after registration but before the deadline must end a finite wait.
static void* PulseMonitor(void* argument)
{
    LowLevelMonitor* monitor = argument;
    SystemNative_LowLevelMonitor_Acquire(monitor);
    SystemNative_LowLevelMonitor_Signal_Release(monitor);
    return NULL;
}

static void MonitorTimedWaitWakesOnSignal(void)
{
    LowLevelMonitor* monitor = SystemNative_LowLevelMonitor_Create();
    CHECK(monitor != NULL);
    if (!monitor) return;
    SystemNative_LowLevelMonitor_Acquire(monitor);
    pthread_t worker;
    int error = pthread_create(&worker, NULL, PulseMonitor, monitor);
    CHECK(error == 0);
    if (!error)
        CHECK(SystemNative_LowLevelMonitor_TimedWait(monitor, 5000));
    SystemNative_LowLevelMonitor_Release(monitor);
    if (!error)
        CHECK(pthread_join(worker, NULL) == 0);
    SystemNative_LowLevelMonitor_Destroy(monitor);
}

static void* WakeFutex(void* argument)
{
    int32_t* value = argument;
    __atomic_store_n(value, 1, __ATOMIC_SEQ_CST);
    SystemNative_LowLevelFutex_WakeByAddressSingle(value);
    return NULL;
}

// Exercise both orders of the registration vs. signal race. Neither a
// changed comparand nor an already registered waiter should time out.
static void FutexTimedWaitWakesOnSignal(void)
{
    for (int i = 0; i < 32; ++i)
    {
        int32_t value = 0;
        pthread_t worker;
        int error = pthread_create(&worker, NULL, WakeFutex, &value);
        CHECK(error == 0);
        if (error)
            break;
        CHECK(SystemNative_LowLevelFutex_WaitOnAddressTimeout(&value, 0, 1000));
        CHECK(pthread_join(worker, NULL) == 0);
        CHECK(value == 1);
    }
}

int main(void)
{
    ThreadsAreDetachedWhenTheyReturn();
    MonitorTimedWaitTimesOut();
    MonitorTimedWaitWakesOnSignal();
    FutexTimedWaitTimesOut();
    FutexTimedWaitWakesOnSignal();

    if (s_failures != 0)
    {
        fprintf(stderr, "%d checks failed\n", s_failures);
        return 1;
    }
    printf("pal_embedded_tests passed\n");
    return 0;
}
