// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern bool PalEmbeddedGetStackBounds(void** low, void** high);
extern "C" unsigned EmbeddedPlatformProcessorCount();
extern "C" void RhpSimdAddSingle(void*, const void*);
extern "C" void RhpSimdSubtractSingle(void*, const void*);
extern "C" void RhpSimdMultiplySingle(void*, const void*);

extern "C" unsigned long long Load64(const volatile void*, int) __asm__("__atomic_load_8");
static volatile unsigned long long s_value = 0x123456789abcdef0ULL;

int main()
{
    void* low;
    void* high;
    if (!PalEmbeddedGetStackBounds(&low, &high) || EmbeddedPlatformProcessorCount() != 1)
        return 1;

    if (Load64(&s_value, __ATOMIC_SEQ_CST) != 0x123456789abcdef0ULL)
        return 4;

    float a[] = {1, -2, 3, 4};
    float b[] = {5, 6, 7, 8};
    RhpSimdAddSingle(a, b);
    if (a[0] != 6 || a[1] != 4 || a[2] != 10 || a[3] != 12)
        return 2;
    RhpSimdSubtractSingle(a, b);
    RhpSimdMultiplySingle(a, b);
    return (a[0] == 5 && a[1] == -12 && a[2] == 21 && a[3] == 32) ? 0 : 3;
}
