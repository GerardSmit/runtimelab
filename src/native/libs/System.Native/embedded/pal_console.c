// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The reads of a terminal for System.Console. The consoles have no terminal (see SystemNative_IsATty), so nothing calls
// these. An app that reads any stream still links them, because the stream of the console overrides Stream.Read.
#include <stdint.h>

#include "pal_compiler.h"

PALEXPORT void SystemNative_InitializeConsoleBeforeRead(uint8_t minChars, uint8_t decisecondsTimeout)
{
    (void)minChars; (void)decisecondsTimeout;
}

PALEXPORT void SystemNative_UninitializeConsoleAfterRead(void) { }

// The end of the input.
PALEXPORT int32_t SystemNative_ReadStdin(void* buffer, int32_t bufferSize)
{
    (void)buffer; (void)bufferSize;
    return 0;
}
