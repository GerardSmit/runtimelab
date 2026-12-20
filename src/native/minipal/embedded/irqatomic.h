// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The atomic library functions of the single-core embedded platforms whose CPU has no load-reserve for some sizes (the
// Allegrex of the PSP has none that its compilers use, and the Broadway of the Wii has none for 64 bits). The
// compiler calls __atomic_* and __sync_* functions for those, and nothing provides them. With one core, and
// threads that only switch on interrupts or blocking calls, masking interrupts makes each operation atomic. Spin
// locks would deadlock: a higher priority thread spinning on a lock never lets the owner run.
//
// An embedded platform includes this from one C file, after defining:
//   IRQ_ATOMIC_ALL_SIZES  1 for the 1, 2, 4 and 8 byte functions, the generic ones and __sync_synchronize, or 0
//                         for the 8 byte functions only
//   IRQ_ATOMIC_HAS_SYNC_BARRIER when the toolchain already provides __sync_synchronize
//   IRQ_ATOMIC_ATTRIBUTES attributes of every function, for example __attribute__((weak)) so that a host can link
//                         its own
// The interrupt mask comes from the CPU below. A multicore platform can instead
// define IRQ_ATOMIC_CUSTOM_LOCK and supply a lock that covers all its cores.

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>

#if defined(IRQ_ATOMIC_CUSTOM_LOCK)
// The including platform supplies irq_atomic_lock and irq_atomic_unlock.
#elif defined(__mips__)
// The Allegrex: mfic/mtic, the same sequence as pspSdkDisableInterrupts, with the nops the pipeline needs.
#define IRQ_ATOMIC_NOPS20 "nop\nnop\nnop\nnop\nnop\nnop\nnop\nnop\nnop\nnop\n" \
                          "nop\nnop\nnop\nnop\nnop\nnop\nnop\nnop\nnop\nnop\n"

static inline unsigned irq_atomic_lock(void)
{
    unsigned state;
    __asm__ volatile(".set push\n.set noreorder\nmfic %0, $0\nmtic $0, $0\n" IRQ_ATOMIC_NOPS20 "nop\n.set pop"
                     : "=r"(state) : : "memory");
    return state;
}

static inline void irq_atomic_unlock(unsigned state)
{
    __asm__ volatile(".set push\n.set noreorder\nmtic %0, $0\n" IRQ_ATOMIC_NOPS20 "nop\n.set pop"
                     : : "r"(state) : "memory");
}
#elif defined(__powerpc__)
// Broadway: clear the external interrupt enable bit (EE) of the MSR, like libogc's _CPU_ISR_Disable.
static inline unsigned irq_atomic_lock(void)
{
    unsigned msr;
    unsigned disabled;
    __asm__ volatile("mfmsr %0\nrlwinm %1, %0, 0, 17, 15\nmtmsr %1" : "=&r"(msr), "=&r"(disabled) : : "memory");
    return msr;
}

static inline void irq_atomic_unlock(unsigned msr)
{
    __asm__ volatile("mtmsr %0" : : "r"(msr) : "memory");
}
#else
#error "irqatomic.h needs the interrupt mask of this CPU"
#endif

#ifndef IRQ_ATOMIC_ATTRIBUTES
#define IRQ_ATOMIC_ATTRIBUTES
#endif

#define IRQ_ATOMIC_RMW(N, T, name, expr)                                                                        \
    static inline T irq_atomic_##name##_##N(volatile T* p, T v, T* newp)                                        \
    {                                                                                                           \
        unsigned s = irq_atomic_lock();                                                                         \
        T old = *p;                                                                                             \
        *newp = (expr);                                                                                         \
        *p = *newp;                                                                                             \
        irq_atomic_unlock(s);                                                                                   \
        return old;                                                                                             \
    }                                                                                                           \
    IRQ_ATOMIC_ATTRIBUTES T irq_atomic_fetch_##name##_##N(volatile T* p, T v, int m) __asm__("__atomic_fetch_" #name "_" #N); \
    T irq_atomic_fetch_##name##_##N(volatile T* p, T v, int m) { T n; (void)m; return irq_atomic_##name##_##N(p, v, &n); } \
    IRQ_ATOMIC_ATTRIBUTES T irq_atomic_##name##_fetch_##N(volatile T* p, T v, int m) __asm__("__atomic_" #name "_fetch_" #N); \
    T irq_atomic_##name##_fetch_##N(volatile T* p, T v, int m) { T n; (void)m; irq_atomic_##name##_##N(p, v, &n); return n; } \
    IRQ_ATOMIC_ATTRIBUTES T irq_sync_fetch_##name##_##N(volatile T* p, T v) __asm__("__sync_fetch_and_" #name "_" #N); \
    T irq_sync_fetch_##name##_##N(volatile T* p, T v) { T n; return irq_atomic_##name##_##N(p, v, &n); }       \
    IRQ_ATOMIC_ATTRIBUTES T irq_sync_##name##_fetch_##N(volatile T* p, T v) __asm__("__sync_" #name "_and_fetch_" #N); \
    T irq_sync_##name##_fetch_##N(volatile T* p, T v) { T n; irq_atomic_##name##_##N(p, v, &n); return n; }

#define IRQ_ATOMIC_SIZED(N, T)                                                                                  \
    IRQ_ATOMIC_ATTRIBUTES T irq_atomic_load_##N(const volatile T* p, int m) __asm__("__atomic_load_" #N);       \
    T irq_atomic_load_##N(const volatile T* p, int m)                                                           \
    {                                                                                                           \
        (void)m;                                                                                                \
        unsigned s = irq_atomic_lock();                                                                         \
        T value = *p;                                                                                           \
        irq_atomic_unlock(s);                                                                                   \
        return value;                                                                                           \
    }                                                                                                           \
    IRQ_ATOMIC_ATTRIBUTES void irq_atomic_store_##N(volatile T* p, T v, int m) __asm__("__atomic_store_" #N);   \
    void irq_atomic_store_##N(volatile T* p, T v, int m)                                                        \
    {                                                                                                           \
        (void)m;                                                                                                \
        unsigned s = irq_atomic_lock();                                                                         \
        *p = v;                                                                                                 \
        irq_atomic_unlock(s);                                                                                   \
    }                                                                                                           \
    IRQ_ATOMIC_ATTRIBUTES T irq_atomic_exchange_##N(volatile T* p, T v, int m) __asm__("__atomic_exchange_" #N); \
    T irq_atomic_exchange_##N(volatile T* p, T v, int m)                                                        \
    {                                                                                                           \
        (void)m;                                                                                                \
        unsigned s = irq_atomic_lock();                                                                         \
        T old = *p;                                                                                             \
        *p = v;                                                                                                 \
        irq_atomic_unlock(s);                                                                                   \
        return old;                                                                                             \
    }                                                                                                           \
    IRQ_ATOMIC_ATTRIBUTES bool irq_atomic_compare_exchange_##N(volatile T* p, T* e, T d, int sm, int fm)        \
        __asm__("__atomic_compare_exchange_" #N);                                                               \
    bool irq_atomic_compare_exchange_##N(volatile T* p, T* e, T d, int sm, int fm)                              \
    {                                                                                                           \
        (void)sm, (void)fm;                                                                                     \
        unsigned s = irq_atomic_lock();                                                                         \
        T old = *p;                                                                                             \
        bool ok = old == *e;                                                                                    \
        if (ok)                                                                                                 \
            *p = d;                                                                                             \
        else                                                                                                    \
            *e = old;                                                                                           \
        irq_atomic_unlock(s);                                                                                   \
        return ok;                                                                                              \
    }                                                                                                           \
    IRQ_ATOMIC_ATTRIBUTES T irq_sync_val_compare_and_swap_##N(volatile T* p, T o, T d)                          \
        __asm__("__sync_val_compare_and_swap_" #N);                                                             \
    T irq_sync_val_compare_and_swap_##N(volatile T* p, T o, T d)                                                \
    {                                                                                                           \
        unsigned s = irq_atomic_lock();                                                                         \
        T old = *p;                                                                                             \
        if (old == o)                                                                                           \
            *p = d;                                                                                             \
        irq_atomic_unlock(s);                                                                                   \
        return old;                                                                                             \
    }                                                                                                           \
    IRQ_ATOMIC_ATTRIBUTES bool irq_sync_bool_compare_and_swap_##N(volatile T* p, T o, T d)                      \
        __asm__("__sync_bool_compare_and_swap_" #N);                                                            \
    bool irq_sync_bool_compare_and_swap_##N(volatile T* p, T o, T d) { return irq_sync_val_compare_and_swap_##N(p, o, d) == o; } \
    IRQ_ATOMIC_ATTRIBUTES T irq_sync_lock_test_and_set_##N(volatile T* p, T v) __asm__("__sync_lock_test_and_set_" #N); \
    T irq_sync_lock_test_and_set_##N(volatile T* p, T v) { return irq_atomic_exchange_##N(p, v, 0); }           \
    IRQ_ATOMIC_ATTRIBUTES void irq_sync_lock_release_##N(volatile T* p) __asm__("__sync_lock_release_" #N);     \
    void irq_sync_lock_release_##N(volatile T* p) { irq_atomic_store_##N(p, 0, 0); }                           \
    IRQ_ATOMIC_RMW(N, T, add, old + v)                                                                          \
    IRQ_ATOMIC_RMW(N, T, sub, old - v)                                                                          \
    IRQ_ATOMIC_RMW(N, T, and, old & v)                                                                          \
    IRQ_ATOMIC_RMW(N, T, or, old | v)                                                                           \
    IRQ_ATOMIC_RMW(N, T, xor, old ^ v)                                                                          \
    IRQ_ATOMIC_RMW(N, T, nand, ~(old & v))

IRQ_ATOMIC_SIZED(8, uint64_t)

#if IRQ_ATOMIC_ALL_SIZES
IRQ_ATOMIC_SIZED(1, uint8_t)
IRQ_ATOMIC_SIZED(2, uint16_t)
IRQ_ATOMIC_SIZED(4, uint32_t)

IRQ_ATOMIC_ATTRIBUTES void irq_atomic_load(size_t n, const volatile void* src, void* dst, int m) __asm__("__atomic_load");
void irq_atomic_load(size_t n, const volatile void* src, void* dst, int m)
{
    (void)m;
    unsigned s = irq_atomic_lock();
    memcpy(dst, (const void*)src, n);
    irq_atomic_unlock(s);
}

IRQ_ATOMIC_ATTRIBUTES void irq_atomic_store(size_t n, volatile void* dst, void* src, int m) __asm__("__atomic_store");
void irq_atomic_store(size_t n, volatile void* dst, void* src, int m)
{
    (void)m;
    unsigned s = irq_atomic_lock();
    memcpy((void*)dst, src, n);
    irq_atomic_unlock(s);
}

IRQ_ATOMIC_ATTRIBUTES void irq_atomic_exchange(size_t n, volatile void* p, void* v, void* ret, int m) __asm__("__atomic_exchange");
void irq_atomic_exchange(size_t n, volatile void* p, void* v, void* ret, int m)
{
    (void)m;
    unsigned s = irq_atomic_lock();
    memcpy(ret, (void*)p, n);
    memcpy((void*)p, v, n);
    irq_atomic_unlock(s);
}

IRQ_ATOMIC_ATTRIBUTES bool irq_atomic_compare_exchange(size_t n, volatile void* p, void* e, void* d, int sm, int fm)
    __asm__("__atomic_compare_exchange");
bool irq_atomic_compare_exchange(size_t n, volatile void* p, void* e, void* d, int sm, int fm)
{
    (void)sm, (void)fm;
    unsigned s = irq_atomic_lock();
    bool ok = memcmp((void*)p, e, n) == 0;
    if (ok)
        memcpy((void*)p, d, n);
    else
        memcpy(e, (void*)p, n);
    irq_atomic_unlock(s);
    return ok;
}

IRQ_ATOMIC_ATTRIBUTES bool irq_atomic_test_and_set(volatile void* p, int m) __asm__("__atomic_test_and_set");
bool irq_atomic_test_and_set(volatile void* p, int m) { return irq_atomic_exchange_1((volatile uint8_t*)p, 1, m) != 0; }

IRQ_ATOMIC_ATTRIBUTES bool irq_atomic_is_lock_free(size_t n, const volatile void* p) __asm__("__atomic_is_lock_free");
bool irq_atomic_is_lock_free(size_t n, const volatile void* p) { (void)n, (void)p; return false; }

#ifndef IRQ_ATOMIC_HAS_SYNC_BARRIER
IRQ_ATOMIC_ATTRIBUTES void irq_sync_synchronize(void) __asm__("__sync_synchronize");
void irq_sync_synchronize(void) { __asm__ volatile("sync" ::: "memory"); }
#endif // IRQ_ATOMIC_HAS_SYNC_BARRIER
#endif // IRQ_ATOMIC_ALL_SIZES
