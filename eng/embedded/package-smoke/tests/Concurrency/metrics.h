// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern unsigned EmbeddedPlatformCurrentProcessor(void);

#ifdef DS
// Sample only the stress workers. No allocation, stack painting or managed
// calls in a poll. These are lower bounds on actual high-water marks.
extern void __real_RhpGcPoll(void* frame);
extern void* RhpGetCurrentThreadShadowStackBottom(void* frame);
extern void RhGetCurrentThreadStackBounds(void* frame, void** low, void** high);
static __thread int sampleWorker;
static volatile unsigned nativePeak, shadowPeak;

void __wrap_RhpGcPoll(void* frame)
{
    if (sampleWorker)
    {
        void *low, *high;
        RhGetCurrentThreadStackBounds(frame, &low, &high);
        uintptr_t sp = (uintptr_t)__builtin_frame_address(0);
        uintptr_t bottom = (uintptr_t)RhpGetCurrentThreadShadowStackBottom(frame);
        unsigned state = irqLock();
        if (sp >= (uintptr_t)low && sp <= (uintptr_t)high && (uintptr_t)high - sp > nativePeak)
            nativePeak = (uintptr_t)high - sp;
        if (bottom && (uintptr_t)frame >= bottom && (uintptr_t)frame - bottom > shadowPeak)
            shadowPeak = (uintptr_t)frame - bottom;
        irqUnlock(state);
    }
    __real_RhpGcPoll(frame);
}
#endif

#ifdef SONY_VITA
#include <psp2/kernel/threadmgr.h>
#endif

int benchmark_pin(int cpu)
{
#if defined(DS)
    (void)cpu;
    sampleWorker = 1;
#elif defined(SONY_VITA)
    return sceKernelChangeThreadCpuAffinityMask(0, SCE_KERNEL_CPU_MASK_USER_0 << cpu) < 0;
#elif defined(WUT)
    if (OSGetThreadAffinity(OSGetCurrentThread()) == OS_THREAD_ATTRIB_AFFINITY_ANY)
        return !OSSetThreadAffinity(OSGetCurrentThread(), 1 << cpu);
#else
    (void)cpu;
#endif
    return 0;
}

int benchmark_cpu(void)
{
    return (int)EmbeddedPlatformCurrentProcessor();
}

// Keep records in the RAM dump on DS. Other targets can use their log or SD card.
static volatile int benchmarkRows[16][8];

void benchmark_row(int id, int count, int checksum, int ms, int bytes, int collections, int pauseUs, int live)
{
    if ((unsigned)id >= 16) return;
#ifdef DS
    if (id == 1 && count == 32)
    {
        bytes = nativePeak;
        pauseUs = shadowPeak;
    }
#endif
    const int row[] = { id, count, checksum, ms, bytes, collections, pauseUs, live };
    for (int i = 0; i < 8; ++i) benchmarkRows[id][i] = row[i];
    const char* format = "bench,%d,%d,%d,%d,%d,%d,%d,%d\n";
#if defined(CTR)
    FILE* file = fopen("sdmc:/concurrency.csv", id == 0 ? "w" : "a");
    if (file)
    {
        fprintf(file, format, id, count, checksum, ms, bytes, collections, pauseUs, live);
        fclose(file);
    }
#endif
#if defined(WUT)
    OSReport(format, id, count, checksum, ms, bytes, collections, pauseUs, live);
#elif defined(SONY_VITA)
    sceClibPrintf(format, id, count, checksum, ms, bytes, collections, pauseUs, live);
#else
    printf(format, id, count, checksum, ms, bytes, collections, pauseUs, live);
#endif
}
