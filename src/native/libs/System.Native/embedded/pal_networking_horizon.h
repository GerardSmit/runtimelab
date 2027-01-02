// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The part of pal_networking.c for the Nintendo 3DS: the soc service, through libctru.

#include <3ds.h>
#include <malloc.h>
#include <sys/iosupport.h>

// All calls go through one session, which takes the next call when it has answered the last one. So a call that blocks
// would also stop the calls of all other threads.
#define SOCKET_CALLS_MUST_NOT_BLOCK 1

// The size that the examples of libctru use. The service keeps the data of the sockets in it.
#define SOC_BUFFER_SIZE 0x100000

// Returns false without a network. The app can have called socInit itself.
static bool StartNetwork(void)
{
    if (FindDevice("soc:") >= 0)
    {
        return true;
    }
    u32* buffer = memalign(0x1000, SOC_BUFFER_SIZE);
    if (buffer == NULL || R_FAILED(socInit(buffer, SOC_BUFFER_SIZE)))
    {
        free(buffer);
        return false;
    }
    return true;
}

s32 _net_convert_error(s32 result); // Of libctru.

// SO_ERROR has an error of the service. It is still "in progress" after a connection that succeeded.
static int ConvertSocketError(int value)
{
    value = value < 0 ? -(int)_net_convert_error(value) : value;
    return value == EINPROGRESS ? 0 : value;
}
