// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "../../../../../../eng/embedded/wince/sdk/wince.h"
#include "PalEmbedded.h"

void PalEmbeddedAttachThread() {}

bool PalEmbeddedGetStackBounds(void** low, void** high)
{
    wince_thread* thread = wince_current_thread();
    *low = (void*)(thread->stackHigh - thread->stackSize);
    *high = (void*)thread->stackHigh;
    return true;
}
