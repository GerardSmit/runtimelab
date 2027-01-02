// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The libraries and the path of the program on Windows CE.
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "pal_compiler.h"
#include "../../../../../eng/embedded/wince/sdk/wince.h"

// The caller frees the path.
PALEXPORT char* SystemNative_GetProcessPath(void)
{
    char path[WINCE_PATH * 3];
    wince_module_path(path, sizeof(path));
    return strdup(path);
}

// The DLLs of the system, such as coredll.dll, for DllImport and NativeLibrary.
PALEXPORT void* SystemNative_LoadLibrary(const char* name)
{
    WCHAR wide[WINCE_PATH];
    return wince_utf16(name, wide, WINCE_PATH) < 0 ? NULL : ce_LoadLibraryW(wide);
}

PALEXPORT void* SystemNative_GetProcAddress(void* handle, const char* name)
{
    // "#123" is an ordinal, as in the .NET runtime for Windows.
    if (name[0] == '#')
    {
        char* end;
        unsigned long ordinal = strtoul(name + 1, &end, 10);
        return *end || ordinal - 1 >= 0xffff ? NULL : ce_GetProcAddressW(handle, (const WCHAR*)ordinal);
    }
    WCHAR wide[WINCE_PATH];
    return wince_utf16(name, wide, WINCE_PATH) < 0 ? NULL : ce_GetProcAddressW(handle, wide);
}

PALEXPORT const void* SystemNative_GetLoadLibraryError(void)
{
    static char text[40];
    snprintf(text, sizeof(text), "Windows CE error %u", (unsigned)ce_GetLastError());
    return text;
}

PALEXPORT void SystemNative_FreeLibrary(void* handle) { ce_FreeLibrary(handle); }
