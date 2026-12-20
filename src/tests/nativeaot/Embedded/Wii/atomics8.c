// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Uses every 64-bit atomic operation that clang turns into a library call for the Broadway, which has no 64-bit
// load-reserve: the operations that the managed code reaches through Interlocked on long (atomicrmw, cmpxchg, and
// atomic loads and stores of 64 bits) and that the runtime's C++ uses. eng/embedded/wii/test-runtime.sh compiles this
// for the Broadway and links it with libaotminipal.a, where the runtime defines the functions, and checks that the
// object calls each of them. The program also checks the results, so that it can run in Dolphin.

#include <stdint.h>
#include <stdio.h>

static volatile uint64_t s_value;
static volatile int s_failures;

#define CHECK(condition) \
    do { if (!(condition)) { printf("%s:%d: check failed: %s\n", __FILE__, __LINE__, #condition); s_failures++; } } while (0)

// Every function is out of line and takes its operands as arguments, so that nothing is folded away.
#define OPERATION(name, expression) \
    __attribute__((noinline)) uint64_t name(volatile uint64_t* p, uint64_t v) { return expression; }

OPERATION(atomic_load, __atomic_load_n(p, __ATOMIC_SEQ_CST))
OPERATION(atomic_exchange, __atomic_exchange_n(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_fetch_add, __atomic_fetch_add(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_fetch_sub, __atomic_fetch_sub(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_fetch_and, __atomic_fetch_and(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_fetch_or, __atomic_fetch_or(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_fetch_xor, __atomic_fetch_xor(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_fetch_nand, __atomic_fetch_nand(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_add_fetch, __atomic_add_fetch(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_sub_fetch, __atomic_sub_fetch(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_and_fetch, __atomic_and_fetch(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_or_fetch, __atomic_or_fetch(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_xor_fetch, __atomic_xor_fetch(p, v, __ATOMIC_SEQ_CST))
OPERATION(atomic_nand_fetch, __atomic_nand_fetch(p, v, __ATOMIC_SEQ_CST))

// The same operations through the older __sync builtins, which clang lowers to the same calls.
OPERATION(sync_fetch_add, __sync_fetch_and_add(p, v))
OPERATION(sync_fetch_sub, __sync_fetch_and_sub(p, v))
OPERATION(sync_fetch_and, __sync_fetch_and_and(p, v))
OPERATION(sync_fetch_or, __sync_fetch_and_or(p, v))
OPERATION(sync_fetch_xor, __sync_fetch_and_xor(p, v))
OPERATION(sync_fetch_nand, __sync_fetch_and_nand(p, v))
OPERATION(sync_add_fetch, __sync_add_and_fetch(p, v))
OPERATION(sync_lock_test_and_set, __sync_lock_test_and_set(p, v))

__attribute__((noinline)) void atomic_store(volatile uint64_t* p, uint64_t v)
{
    __atomic_store_n(p, v, __ATOMIC_SEQ_CST);
}

// A strong exchange, a weak one, and the compare-exchange that the min and max loops of Interlocked use.
__attribute__((noinline)) int atomic_compare_exchange(volatile uint64_t* p, uint64_t* expected, uint64_t desired)
{
    return __atomic_compare_exchange_n(p, expected, desired, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
}

__attribute__((noinline)) int atomic_compare_exchange_weak(volatile uint64_t* p, uint64_t* expected, uint64_t desired)
{
    return __atomic_compare_exchange_n(p, expected, desired, 1, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE);
}

__attribute__((noinline)) uint64_t sync_val_compare_and_swap(volatile uint64_t* p, uint64_t expected, uint64_t desired)
{
    return __sync_val_compare_and_swap(p, expected, desired);
}

__attribute__((noinline)) int sync_bool_compare_and_swap(volatile uint64_t* p, uint64_t expected, uint64_t desired)
{
    return __sync_bool_compare_and_swap(p, expected, desired);
}

__attribute__((noinline)) uint64_t atomic_max(volatile uint64_t* p, uint64_t v)
{
    uint64_t old = __atomic_load_n(p, __ATOMIC_RELAXED);
    while (old < v && !__atomic_compare_exchange_n(p, &old, v, 1, __ATOMIC_SEQ_CST, __ATOMIC_RELAXED))
    {
    }
    return old;
}

int main(void)
{
    // A value with bits in both halves, and an increment that carries into the upper half.
    const uint64_t big = 0x00000001FFFFFFFFULL;

    atomic_store(&s_value, big);
    CHECK(atomic_load(&s_value, 0) == big);
    CHECK(atomic_fetch_add(&s_value, 1) == big);
    CHECK(s_value == 0x0000000200000000ULL);
    CHECK(atomic_fetch_sub(&s_value, 1) == 0x0000000200000000ULL);
    CHECK(s_value == big);
    CHECK(atomic_exchange(&s_value, 0xF0F0F0F00F0F0F0FULL) == big);
    CHECK(atomic_fetch_and(&s_value, 0xFF00FF00FF00FF00ULL) == 0xF0F0F0F00F0F0F0FULL);
    CHECK(s_value == 0xF000F0000F000F00ULL);
    atomic_store(&s_value, 1);
    CHECK(atomic_fetch_or(&s_value, 0x100000000ULL) == 1);
    CHECK(atomic_fetch_xor(&s_value, 0x100000003ULL) == 0x100000001ULL);
    CHECK(s_value == 2);
    CHECK(atomic_fetch_nand(&s_value, 3) == 2);
    CHECK(s_value == ~(uint64_t)2);
    CHECK(atomic_add_fetch(&s_value, 3) == 0);
    CHECK(atomic_sub_fetch(&s_value, 1) == UINT64_MAX);
    CHECK(atomic_and_fetch(&s_value, 0xFFFF0000FFFF0000ULL) == 0xFFFF0000FFFF0000ULL);
    CHECK(atomic_or_fetch(&s_value, 0xFFULL) == 0xFFFF0000FFFF00FFULL);
    CHECK(atomic_xor_fetch(&s_value, 0xFFFFFFFFFFFFFFFFULL) == 0x0000FFFF0000FF00ULL);
    CHECK(atomic_nand_fetch(&s_value, 0xFF00ULL) == ~0xFF00ULL);

    atomic_store(&s_value, 10);
    CHECK(sync_fetch_add(&s_value, 5) == 10);
    CHECK(sync_fetch_sub(&s_value, 3) == 15);
    CHECK(sync_fetch_and(&s_value, 6) == 12);
    CHECK(sync_fetch_or(&s_value, 9) == 4);
    CHECK(sync_fetch_xor(&s_value, 5) == 13);
    CHECK(s_value == 8);
    CHECK(sync_fetch_nand(&s_value, 12) == 8);
    CHECK(s_value == ~(uint64_t)8);
    atomic_store(&s_value, 1);
    CHECK(sync_add_fetch(&s_value, 1) == 2);
    CHECK(sync_lock_test_and_set(&s_value, 7) == 2);
    CHECK(s_value == 7);

    uint64_t expected = 7;
    CHECK(atomic_compare_exchange(&s_value, &expected, big));
    CHECK(s_value == big);
    expected = 1;
    CHECK(!atomic_compare_exchange(&s_value, &expected, 2));
    CHECK(expected == big);
    CHECK(atomic_compare_exchange_weak(&s_value, &expected, 3) || s_value == big);
    atomic_store(&s_value, 3);
    CHECK(sync_val_compare_and_swap(&s_value, 3, big) == 3);
    CHECK(sync_val_compare_and_swap(&s_value, 3, 4) == big);
    CHECK(sync_bool_compare_and_swap(&s_value, big, 5));
    CHECK(!sync_bool_compare_and_swap(&s_value, big, 6));
    CHECK(atomic_max(&s_value, 0x100000000ULL) == 5);
    CHECK(s_value == 0x100000000ULL);

    printf(s_failures == 0 ? "PASS atomics8\n" : "FAIL atomics8\n");
    return s_failures;
}
