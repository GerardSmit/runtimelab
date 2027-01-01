// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The POSIX threads that the runtime uses, on the threads, critical sections and events of Windows CE. newlib declares
// them but has no implementation. A pthread_t is the address of the wince_thread, and a mutex or a condition holds the
// address of its object, which a static one gets at its first use.

#include <errno.h>
#include <limits.h>
#include <pthread.h>
#include <sched.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>
#include "wince.h"

// One lock for the lists of waiters, the keys and the ends of threads, all held for a few instructions.
static ce_lock listLock;

__attribute__((constructor(101))) static void initialize(void)
{
    ce_InitializeCriticalSection(&listLock);
}

static void lockLists(void) { ce_EnterCriticalSection(&listLock); }
static void unlockLists(void) { ce_LeaveCriticalSection(&listLock); }

static uint64_t nanoseconds(clockid_t clock)
{
    struct timespec now;
    clock_gettime(clock, &now);
    return (uint64_t)now.tv_sec * 1000000000u + now.tv_nsec;
}

// Returns the address of an object that *handle holds, and creates it if the handle is that of a static initializer.
static void* resolve(uint32_t* handle, int (*create)(uint32_t*))
{
    uint32_t value = *(volatile uint32_t*)handle;
    if (__builtin_expect(value == 0xffffffffu, 0))
    {
        uint32_t created;
        if (create(&created))
            abort();
        value = (uint32_t)ce_InterlockedCompareExchange((volatile int32_t*)handle, (int32_t)created, -1);
        if (value != 0xffffffffu)
            free((void*)created);
        else
            value = created;
    }
    return (void*)value;
}

// Mutexes. All of them are recursive, as critical sections are.

static int createMutex(uint32_t* result)
{
    ce_lock* lock = malloc(sizeof(ce_lock));
    if (!lock)
        return ENOMEM;
    ce_InitializeCriticalSection(lock);
    *result = (uint32_t)lock;
    return 0;
}

static ce_lock* mutexOf(pthread_mutex_t* mutex) { return resolve(mutex, createMutex); }

int pthread_mutexattr_init(pthread_mutexattr_t* attributes) { memset(attributes, 0, sizeof(*attributes)); return 0; }
int pthread_mutexattr_destroy(pthread_mutexattr_t* attributes) { (void)attributes; return 0; }
int pthread_mutexattr_settype(pthread_mutexattr_t* attributes, int type) { attributes->type = type; return 0; }
int pthread_mutex_init(pthread_mutex_t* mutex, const pthread_mutexattr_t* attributes) { (void)attributes; return createMutex(mutex); }
int pthread_mutex_lock(pthread_mutex_t* mutex) { ce_EnterCriticalSection(mutexOf(mutex)); return 0; }
int pthread_mutex_trylock(pthread_mutex_t* mutex) { return ce_TryEnterCriticalSection(mutexOf(mutex)) ? 0 : EBUSY; }
int pthread_mutex_unlock(pthread_mutex_t* mutex) { ce_LeaveCriticalSection(mutexOf(mutex)); return 0; }

int pthread_mutex_destroy(pthread_mutex_t* mutex)
{
    if (*mutex != 0xffffffffu)
    {
        ce_DeleteCriticalSection((ce_lock*)*mutex);
        free((void*)*mutex);
    }
    return 0;
}

// Conditions. Each thread waits for its own event, so that a signal wakes exactly one thread that waited before it.

typedef struct { wince_thread* first; wince_thread** last; clockid_t clock; } condition;

static int newCondition(uint32_t* result, clockid_t clock)
{
    condition* c = malloc(sizeof(condition));
    if (!c)
        return ENOMEM;
    *c = (condition){NULL, &c->first, clock};
    *result = (uint32_t)c;
    return 0;
}

static int createCondition(uint32_t* result) { return newCondition(result, CLOCK_REALTIME); }
static condition* conditionOf(pthread_cond_t* cond) { return resolve(cond, createCondition); }

int pthread_condattr_init(pthread_condattr_t* attributes)
{
    memset(attributes, 0, sizeof(*attributes));
    attributes->clock = CLOCK_REALTIME;
    return 0;
}
int pthread_condattr_destroy(pthread_condattr_t* attributes) { (void)attributes; return 0; }
int pthread_condattr_setclock(pthread_condattr_t* attributes, clockid_t clock) { attributes->clock = clock; return 0; }
int pthread_cond_init(pthread_cond_t* cond, const pthread_condattr_t* attributes)
{
    return newCondition(cond, attributes ? attributes->clock : CLOCK_REALTIME);
}
int pthread_cond_destroy(pthread_cond_t* cond)
{
    if (*cond != 0xffffffffu)
        free((void*)*cond);
    return 0;
}

static int wait(condition* c, pthread_mutex_t* mutex, const struct timespec* deadline)
{
    wince_thread* self = wince_current_thread();
    lockLists();
    self->waiting = true;
    self->nextWaiter = NULL;
    *c->last = self;
    c->last = &self->nextWaiter;
    unlockLists();
    pthread_mutex_unlock(mutex);

    // The event can still be set from an earlier signal that came together with a timeout, so only "waiting" counts.
    uint64_t end = deadline ? (uint64_t)deadline->tv_sec * 1000000000u + deadline->tv_nsec : UINT64_MAX;
    int result = 0;
    for (bool signaled = false; !signaled && !result;)
    {
        uint64_t left = 1000;
        if (deadline)
        {
            uint64_t now = nanoseconds(c->clock);
            left = now >= end ? 0 : (end - now + 999999) / 1000000;
        }
        ce_WaitForSingleObject(self->wakeup, left > 1000 ? 1000 : (uint32_t)left);
        lockLists();
        signaled = !self->waiting;
        if (!signaled && !left)
        {
            wince_thread** link = &c->first;
            while (*link != self)
                link = &(*link)->nextWaiter;
            *link = self->nextWaiter;
            if (c->last == &self->nextWaiter)
                c->last = link;
            self->waiting = false;
            result = ETIMEDOUT;
        }
        unlockLists();
    }
    pthread_mutex_lock(mutex);
    return result;
}

static int wake(pthread_cond_t* cond, bool all)
{
    condition* c = conditionOf(cond);
    lockLists();
    while (c->first)
    {
        wince_thread* thread = c->first;
        c->first = thread->nextWaiter;
        if (!c->first)
            c->last = &c->first;
        thread->waiting = false;
        ce_EventModify(thread->wakeup, 3); // SetEvent
        if (!all)
            break;
    }
    unlockLists();
    return 0;
}

int pthread_cond_wait(pthread_cond_t* cond, pthread_mutex_t* mutex) { return wait(conditionOf(cond), mutex, NULL); }
int pthread_cond_timedwait(pthread_cond_t* cond, pthread_mutex_t* mutex, const struct timespec* deadline)
{
    return wait(conditionOf(cond), mutex, deadline);
}
int pthread_cond_signal(pthread_cond_t* cond) { return wake(cond, false); }
int pthread_cond_broadcast(pthread_cond_t* cond) { return wake(cond, true); }

// Thread-specific values.

static void (*destructors[WINCE_KEYS])(void*);
static bool usedKeys[WINCE_KEYS];

int pthread_key_create(pthread_key_t* key, void (*destructor)(void*))
{
    int result = EAGAIN;
    lockLists();
    for (unsigned i = 0; i < WINCE_KEYS; i++)
    {
        if (!usedKeys[i])
        {
            usedKeys[i] = true;
            destructors[i] = destructor;
            *key = i;
            result = 0;
            break;
        }
    }
    unlockLists();
    return result;
}
int pthread_key_delete(pthread_key_t key) { usedKeys[key] = false; destructors[key] = NULL; return 0; }
void* pthread_getspecific(pthread_key_t key) { return (void*)wince_current_thread()->values[key]; }
int pthread_setspecific(pthread_key_t key, const void* value) { wince_current_thread()->values[key] = value; return 0; }

// The destructors of the thread_local objects of C++. Those of the main thread never run, as on any exit of a process.
typedef struct destruction { struct destruction* next; void (*destroy)(void*); void* object; } destruction;
static _Thread_local destruction* destructions;

int __cxa_thread_atexit(void (*destroy)(void*), void* object, void* module)
{
    (void)module;
    destruction* entry = malloc(sizeof(destruction));
    if (!entry)
        return -1;
    *entry = (destruction){destructions, destroy, object};
    destructions = entry;
    return 0;
}

void wince_run_destructors(wince_thread* thread)
{
    for (destruction* entry; (entry = destructions) != NULL;)
    {
        destructions = entry->next;
        entry->destroy(entry->object);
        free(entry);
    }
    for (int round = 0; round < 4; round++)
    {
        bool again = false;
        for (unsigned i = 0; i < WINCE_KEYS; i++)
        {
            void* value = (void*)thread->values[i];
            thread->values[i] = NULL;
            if (value && destructors[i])
            {
                destructors[i](value);
                again = true;
            }
        }
        if (!again)
            break;
    }
}

int pthread_once(pthread_once_t* once, void (*initialize)(void))
{
    // init_executed is 0, 1 while a thread runs the function, and 2 after it.
    volatile int32_t* state = (volatile int32_t*)&once->init_executed;
    while (*state != 2)
    {
        if (ce_InterlockedCompareExchange(state, 1, 0) == 0)
        {
            initialize();
            ce_InterlockedCompareExchange(state, 2, 1);
        }
        else if (*state != 2)
            ce_Sleep(1);
    }
    return 0;
}

// Threads.

int pthread_attr_init(pthread_attr_t* attributes)
{
    memset(attributes, 0, sizeof(*attributes));
    attributes->is_initialized = 1;
    attributes->stacksize = (int)&__pe_stack_reserve;
    attributes->detachstate = PTHREAD_CREATE_JOINABLE;
    return 0;
}
int pthread_attr_destroy(pthread_attr_t* attributes) { (void)attributes; return 0; }
int pthread_attr_setstacksize(pthread_attr_t* attributes, size_t size) { attributes->stacksize = (int)size; return 0; }
int pthread_attr_getstacksize(const pthread_attr_t* attributes, size_t* size) { *size = attributes->stacksize; return 0; }
int pthread_attr_setdetachstate(pthread_attr_t* attributes, int state) { attributes->detachstate = state; return 0; }
// The runtime only sets the default priority, which CreateThread gives a thread anyway.
int pthread_attr_setschedparam(pthread_attr_t* attributes, const struct sched_param* parameters) { attributes->schedparam = *parameters; return 0; }
int pthread_attr_getschedparam(const pthread_attr_t* attributes, struct sched_param* parameters) { *parameters = attributes->schedparam; return 0; }
int pthread_attr_setschedpolicy(pthread_attr_t* attributes, int policy) { attributes->schedpolicy = policy; return 0; }

uint32_t wince_thread_main(wince_thread* thread, void* stack)
{
    wince_adopt_thread(thread, stack);
    thread->result = thread->start(thread->argument);
    wince_run_destructors(thread);
    ce_TlsSetValue(wince_tls_slot, NULL);
    lockLists();
    thread->finished = true;
    bool detached = thread->detached;
    unlockLists();
    // pthread_join frees a thread that is not detached, after it has ended.
    if (detached)
        wince_free_thread(thread);
    return 0;
}

int pthread_create(pthread_t* result, const pthread_attr_t* attributes, void* (*start)(void*), void* argument)
{
    wince_thread* thread = wince_new_thread();
    if (!thread)
        return EAGAIN;
    thread->start = start;
    thread->argument = argument;
    thread->detached = attributes && attributes->detachstate == PTHREAD_CREATE_DETACHED;
    thread->stackSize = attributes ? (size_t)attributes->stacksize : (size_t)&__pe_stack_reserve;
    *result = (pthread_t)thread;
    // STACK_SIZE_PARAM_IS_A_RESERVATION and CREATE_SUSPENDED: the thread can free itself before CreateThread returns.
    thread->handle = ce_CreateThread(NULL, thread->stackSize, wince_thread_entry, thread, 0x10000 | 4, NULL);
    if (!thread->handle)
    {
        wince_free_thread(thread);
        return EAGAIN;
    }
    ce_ResumeThread(thread->handle);
    return 0;
}

int pthread_join(pthread_t id, void** result)
{
    wince_thread* thread = (wince_thread*)id;
    while (ce_WaitForSingleObject(thread->handle, 1000) == CE_WAIT_TIMEOUT)
        ;
    if (result)
        *result = thread->result;
    wince_free_thread(thread);
    return 0;
}

int pthread_detach(pthread_t id)
{
    wince_thread* thread = (wince_thread*)id;
    lockLists();
    bool finished = thread->finished;
    thread->detached = true;
    unlockLists();
    if (finished)
        wince_free_thread(thread);
    return 0;
}

pthread_t pthread_self(void) { return (pthread_t)wince_current_thread(); }
int pthread_equal(pthread_t a, pthread_t b) { return a == b; }
int pthread_setname_np(pthread_t thread, const char* name) { (void)thread; (void)name; return 0; }

int sched_yield(void) { ce_Sleep(0); return 0; }
int sched_get_priority_min(int policy) { (void)policy; return 0; }
int sched_get_priority_max(int policy) { (void)policy; return 7; }
