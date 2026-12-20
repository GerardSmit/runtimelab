// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Stand-ins for the parts of the runtime and minipal that pal_embedded.c calls, so that it runs on the build
// machine. The memory functions are never reached by the tests.

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>
#include <time.h>

void* EmbeddedReserveMemory(size_t size, size_t alignment) { return NULL; }
bool EmbeddedReleaseMemory(void* address, size_t size) { return false; }
bool EmbeddedCommitMemory(void* address, size_t size) { return false; }
bool EmbeddedDecommitMemory(void* address, size_t size) { return false; }

void minipal_get_non_cryptographically_secure_random_bytes(uint8_t* buffer, int32_t bufferLength)
{
    memset(buffer, 4, (size_t)bufferLength);
}

int32_t minipal_get_cryptographically_secure_random_bytes(uint8_t* buffer, int32_t bufferLength)
{
    return -1;
}

int64_t minipal_hires_ticks(void)
{
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000000000 + now.tv_nsec;
}

int64_t minipal_lowres_ticks(void)
{
    return minipal_hires_ticks() / 1000000;
}

void EmbeddedPlatformDebugOutput(const char* message, size_t length)
{
}

uint32_t EmbeddedPlatformCurrentProcessor(void)
{
    return 0;
}

#ifdef TARGET_NDS
void EmbeddedPlatformSleep(uint32_t milliseconds)
{
    struct timespec delay = { 0, (long)milliseconds * 1000000 };
    nanosleep(&delay, NULL);
}
#endif
