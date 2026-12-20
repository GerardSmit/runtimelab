// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

#include <stdint.h>

// Single owner, polled after returning from the frame callback. The total
// issued to allocation contexts can fall when the GC recovers unused tails.
struct NdsIdleCollection
{
    uint64_t baseline;
    uint32_t collections;
    bool observed;

    bool Due(uint64_t allocated, uint32_t count, uint32_t nurseryBytes, bool idle)
    {
        if (!observed || count != collections)
        {
            // A natural or explicit collection already paid this debt. At the
            // first poll, include the allocations made during initialization.
            if (observed)
                baseline = allocated;
            observed = true;
            collections = count;
        }

        // Leave headroom for several allocation contexts on busy frames.
        return idle && nurseryBytes != 0 && allocated > baseline &&
               allocated - baseline >= (uint64_t)nurseryBytes * 17 / 20;
    }

    void Collected(uint64_t allocated, uint32_t count)
    {
        baseline = allocated;
        collections = count;
        observed = true;
    }
};
