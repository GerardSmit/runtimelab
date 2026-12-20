// The C++ ABI functions that clang-built C++ without exceptions needs. pspdev's libstdc++ and libsupc++
// use the EABI, so they cannot provide them.
#include <pthread.h>
#include <stddef.h>
#include <stdlib.h>

namespace std
{
struct nothrow_t
{
    explicit nothrow_t() = default;
};
extern const nothrow_t nothrow;
const nothrow_t nothrow{};
}

static void* Allocate(size_t size)
{
    return malloc(size != 0 ? size : 1);
}

// Without exceptions there is no std::bad_alloc to throw.
static void* AllocateOrAbort(size_t size)
{
    void* p = Allocate(size);
    if (p == nullptr)
        abort();
    return p;
}

void* operator new(size_t size) { return AllocateOrAbort(size); }
void* operator new[](size_t size) { return AllocateOrAbort(size); }
void* operator new(size_t size, const std::nothrow_t&) noexcept { return Allocate(size); }
void* operator new[](size_t size, const std::nothrow_t&) noexcept { return Allocate(size); }
void operator delete(void* p) noexcept { free(p); }
void operator delete[](void* p) noexcept { free(p); }
void operator delete(void* p, size_t) noexcept { free(p); }
void operator delete[](void* p, size_t) noexcept { free(p); }
void operator delete(void* p, const std::nothrow_t&) noexcept { free(p); }
void operator delete[](void* p, const std::nothrow_t&) noexcept { free(p); }

// Destructors of thread_local objects run when a pthread exits, newest first. pthread-embedded calls the
// destructor of the most recently set key first, and this key is set after the one of the emulated TLS that
// holds the objects, so they are still there.
struct ThreadDestructor
{
    void (*destructor)(void*);
    void* object;
    ThreadDestructor* next;
};

static pthread_key_t s_destructorKey;
static pthread_once_t s_destructorKeyOnce = PTHREAD_ONCE_INIT;

static void RunThreadDestructors(void* list)
{
    for (ThreadDestructor* entry = (ThreadDestructor*)list; entry != nullptr;)
    {
        ThreadDestructor* next = entry->next;
        entry->destructor(entry->object);
        free(entry);
        entry = next;
    }
}

static void CreateDestructorKey()
{
    if (pthread_key_create(&s_destructorKey, RunThreadDestructors) != 0)
        abort();
}

extern "C" int __cxa_thread_atexit(void (*destructor)(void*), void* object, void* dso)
{
    (void)dso;
    pthread_once(&s_destructorKeyOnce, CreateDestructorKey);
    ThreadDestructor* entry = (ThreadDestructor*)malloc(sizeof(ThreadDestructor));
    if (entry == nullptr)
        return -1;
    entry->destructor = destructor;
    entry->object = object;
    entry->next = (ThreadDestructor*)pthread_getspecific(s_destructorKey);
    return pthread_setspecific(s_destructorKey, entry);
}
