// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"

// Defined in PalUnix.cpp and read by "RhGetCurrentThunkContext".
extern PLATFORM_THREAD_LOCAL intptr_t tls_thunkData;

// Called by "RhCommonStub" of linux-armv6 (see "arm/InteropThunksHelpersArmV6.S").
extern "C" void RhpArmV6SetThunkContext(intptr_t context)
{
    tls_thunkData = context;
}
