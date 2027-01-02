// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "CommonTypes.h"
#include "CommonMacros.h"
#include "Pal.h"
#include "volatile.h"

#include <minipal/time.h>

#include "CollectionWaiters.h"

static int32_t s_count = 0;

void CollectionWaiters::Enter()
{
    PalInterlockedIncrement(&s_count);
}

void CollectionWaiters::Leave()
{
    PalInterlockedDecrement(&s_count);
}

void CollectionWaiters::LetRun()
{
#ifdef FEATURE_WASM_COOPERATIVE_THREADS
    // No other thread runs during a collection, so none is counted here that only needs a turn.
    PalSwitchToThread();
#endif

    if (VolatileLoad(&s_count) == 0)
    {
        return;
    }

    // The limit keeps explicit collections going if there are more waiting threads than processors, or if a thread
    // waits for something that takes longer, such as a background collection.
    int64_t end = minipal_hires_ticks() + minipal_hires_tick_frequency() / 1000;
    do
    {
        PalSwitchToThread();
    } while ((VolatileLoad(&s_count) != 0) && (minipal_hires_ticks() < end));
}
