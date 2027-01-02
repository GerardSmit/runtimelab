// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The platforms without shared libraries. An app can have a registry of static symbols instead.
#include <errno.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>

#include "pal_compiler.h"

static bool isTls;

__attribute__((weak)) PALEXPORT void* SystemNative_LoadLibrary(const char* name)
{
    // Without EMBEDDED_TLS, the TLS of the managed libraries is OpenSSL, which is not in the package. See issue #921.
    isTls = strstr(name, "System.Security.Cryptography.Native.OpenSsl") != NULL;
    errno = ENOTSUP;
    return NULL;
}

__attribute__((weak)) PALEXPORT void* SystemNative_GetProcAddress(void* handle, const char* name)
{
    (void)handle;
    (void)name;
    errno = ENOTSUP;
    return NULL;
}

__attribute__((weak)) PALEXPORT const void* SystemNative_GetLoadLibraryError(void)
{
    return isTls ? "TLS (https) is not supported on this platform yet" : "This platform has no shared libraries";
}

__attribute__((weak)) PALEXPORT void SystemNative_FreeLibrary(void* handle) { (void)handle; }

// The path depends on how the program was started.
__attribute__((weak)) PALEXPORT char* SystemNative_GetProcessPath(void)
{
    errno = ENOTSUP;
    return NULL;
}
