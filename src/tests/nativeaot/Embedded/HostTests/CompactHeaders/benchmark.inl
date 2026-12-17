// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "embedded/embeddedmemory.h"
#include <cstdio>
#include <sys/mman.h>
#include <time.h>

extern size_t peakCommitted;

static void CheckBenchmark(bool condition)
{
    if (!condition)
        abort();
}

static int64_t NowNs()
{
    timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return ts.tv_sec * 1000000000LL + ts.tv_nsec;
}

static int BenchmarkHeaders(IGCHeap* heap, int argc, char** argv)
{
    if (argc != 2)
        return 2;
    int payload = atoi(argv[1]);
    if (payload < 4 || payload > 252 || payload % 4)
        return 2;

    // First field is the next reference. The remaining fields are scalar.
    static struct
    {
        CGCDescSeries series;
        size_t count;
        MethodTable mt;
    } link;
    link.count = 1;
    link.mt.m_baseSize = 8 + payload;
    link.mt.m_flags = MTFlag_ContainsGCPointers;
    link.series.SetSeriesOffset(4);
    link.series.SetSeriesCount(1);
    link.series.seriessize -= link.mt.m_baseSize;

    auto table = g_HandleTableMap.pBuckets[0]->pTable[GetCurrentThreadHomeHeapNumber()];
    OBJECTHANDLE root = HndCreateHandle(table, HNDTYPE_DEFAULT, nullptr);
    CheckBenchmark(root);
    auto collect = [&]() {
        HRESULT hr = heap->GarbageCollect(2, false, collection_blocking | collection_compacting);
        CheckBenchmark(SUCCEEDED(hr));
    };
    auto append = [&]() {
        Object* node = AllocateObject(&link.mt);
        CheckBenchmark(node);
        WriteBarrier(((Object**)node) + 1, HndFetchHandle(root));
        HndAssignHandle(root, node);
    };

    for (int i = 0; i < 2048; ++i)
        append();
    HndAssignHandle(root, nullptr);
    collect();
    // Measure the spacing of consecutive allocations in the same context.
    append();
    uintptr_t first = (uintptr_t)HndFetchHandle(root);
    append();
    size_t stride = (uintptr_t)HndFetchHandle(root) - first;
    CheckBenchmark(stride == (size_t)payload + 4 || stride == (size_t)payload + 8);
    HndAssignHandle(root, nullptr);
    collect();
    size_t initial = heap->GetTotalBytesInUse();
    const char* nodes = getenv("HEADER_NODES");
    int count = nodes ? atoi(nodes) : 50000;
    CheckBenchmark(count > 0 && count <= 50000);
    int64_t start = NowNs();
    for (int i = 0; i < count; ++i)
        append();
    int64_t build = NowNs() - start;
    collect();
    size_t live = heap->GetTotalBytesInUse() - initial;
    size_t peak = peakCommitted;
    constexpr int passes = 32;
    start = NowNs();
    for (int i = 0; i < passes; ++i)
    {
        Object* p = HndFetchHandle(root);
        int visited = 0;
        while (p)
        {
            CheckBenchmark(p->RawGetMethodTable() == &link.mt);
            p = ((Object**)p)[1];
            ++visited;
        }
        CheckBenchmark(visited == count);
    }
    int64_t walk = NowNs() - start;
    constexpr int collections = 8;
    start = NowNs();
    for (int i = 0; i < collections; ++i)
        collect();
    int64_t gc = NowNs() - start;

    // The test platform keeps decommitted pages backed. Count resident
    // window pages separately from the collector's logical commit count.
    unsigned char resident[8192];
    size_t window = EmbeddedGetWindowSize();
    CheckBenchmark(window <= sizeof(resident) * 4096);
    CheckBenchmark(mincore((void*)(EmbeddedGetWindowEnd() - window), window, resident) == 0);
    int windowKiB = 0;
    for (size_t i = 0; i < window / 4096; ++i)
        windowKiB += (resident[i] & 1) * 4;

    // ru_maxrss includes the parent's resident set at fork. VmHWM describes
    // this executable and excludes the benchmark driver.
    FILE* status = fopen("/proc/self/status", "r");
    CheckBenchmark(status);
    long peakRss = 0;
    char line[256];
    while (fgets(line, sizeof(line), status))
    {
        if (sscanf(line, "VmHWM: %ld", &peakRss) == 1)
            break;
    }
    fclose(status);
    CheckBenchmark(peakRss > 0);
    // Drop the root and measure allocation plus automatic collections.
    HndAssignHandle(root, nullptr);
    collect();
    constexpr int churnCount = 1000000;
    start = NowNs();
    for (int i = 0; i < churnCount; ++i)
    {
        if ((i & 511) == 0)
            HndAssignHandle(root, nullptr);
        append();
    }
    int64_t churn = NowNs() - start;
    printf("%d,%zu,%zu,%zu,%d,%ld,%.3f,%.3f,%.3f,%.3f\n", payload, stride, live, peak, windowKiB, peakRss,
           (double)build / count, (double)walk / (passes * count),
           (double)gc / (collections * 1000), (double)churn / churnCount);
    return 0;
}
