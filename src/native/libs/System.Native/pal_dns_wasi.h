// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

#include "pal_compiler.h"
#include "pal_types.h"
#include "pal_networking.h"

// What SystemNative_ResolveNextAddress found.
enum
{
    ResolveAddressState_Address = 0, // "address" holds the next one
    ResolveAddressState_Pending = 1, // wait for the pollable of the stream
    ResolveAddressState_End = 2,
};

/**
 * Starts a lookup and returns its stream. Returns a GetAddrInfoErrorFlags value, or -1 where there is no
 * asynchronous lookup (preview 1).
 */
PALEXPORT int32_t SystemNative_StartResolveAddresses(const uint8_t* name, int32_t nameLength, int32_t* stream);

/** Reads the next address of a lookup without blocking. Returns a GetAddrInfoErrorFlags value. */
PALEXPORT int32_t SystemNative_ResolveNextAddress(int32_t stream, IPAddress* address, int32_t* state);

/** Returns the handle of a new wasi:io/poll pollable of the stream. The caller owns it and drops it before the stream. */
PALEXPORT int32_t SystemNative_SubscribeResolveAddresses(int32_t stream);

PALEXPORT void SystemNative_DropResolveAddresses(int32_t stream);
