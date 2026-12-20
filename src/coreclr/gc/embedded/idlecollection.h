// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

#include <stdint.h>

// Idle-time young collections for an embedded host with a frame loop
// (FEATURE_EMBEDDED_IDLE_GC). Single owner, polled after the host returns from
// its managed frame callback. The total issued to allocation contexts can fall
// when the GC recovers unused tails.
struct EmbeddedIdleCollection
{
    uint64_t baseline;
    uint32_t collections;
    bool observed;

    // Due once the allocations since the last collection reach the given
    // percentage of the nursery.
    bool Due(uint64_t allocated, uint32_t count, uint32_t nurseryBytes, uint32_t percent, bool idle)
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
               allocated - baseline >= (uint64_t)nurseryBytes * percent / 100;
    }

    void Collected(uint64_t allocated, uint32_t count)
    {
        baseline = allocated;
        collections = count;
        observed = true;
    }
};
