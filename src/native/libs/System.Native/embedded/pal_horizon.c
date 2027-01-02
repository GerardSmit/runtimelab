// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The secure random source of the Nintendo 3DS: its SSL service, through libctru.

#include <3ds.h>
#include <pthread.h>

int32_t EmbeddedSecureRandomBytes(uint8_t* buffer, int32_t bufferLength);
int32_t EmbeddedSecureRandomBytes(uint8_t* buffer, int32_t bufferLength)
{
    static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
    static bool started;
    pthread_mutex_lock(&lock);
    started = started || R_SUCCEEDED(sslcInit(0));
    bool filled = started && R_SUCCEEDED(sslcGenerateRandomData(buffer, (u32)bufferLength));
    pthread_mutex_unlock(&lock);
    return filled ? 0 : -1;
}
