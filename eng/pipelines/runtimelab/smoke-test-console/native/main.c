// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// A host of the project instead of the default one.
#include "greeting.h"

#if defined(SONY_PSP)
#include <pspkernel.h>
PSP_MODULE_INFO("ConsoleSmokeTest", 0, 1, 0);
#endif

extern int game_run(void);

int main(void)
{
    return game_run() == EXPECTED && get_greeting()[0] == 'H' ? 0 : 1;
}
