// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The part of pal_networking.c for the Wii U: nsysnet, through WUT.

// TODO-LLVM: never block in the system, because the emulator Cemu has no accept that blocks, and its select, from which
// WUT makes poll, does not wait without a timeout; remove once Cemu has both. See issue #928.
#define SOCKET_CALLS_MUST_NOT_BLOCK 1

// TODO-LLVM: look at the data if FIONREAD says that there is none, because Cemu does not know the option that it reads
// and reports no error; remove once Cemu has it. See issue #928.
#define FIONREAD_MAY_DO_NOTHING 1

// WUT does that before main, with the connection of the console's settings.
static bool StartNetwork(void) { return true; }

// SO_ERROR has an error of nsysnet, which WUT converts only for the calls that fail.
static int ConvertSocketError(int value)
{
    switch (value)
    {
        case 2: return ETIMEDOUT;
        case 5: return ECONNABORTED;
        case 7: return ECONNREFUSED;
        case 8: return ECONNRESET;
        case 22: return 0; // In progress.
        case 30: return ENETUNREACH;
        // Cemu gives the error of its own computer.
        default: return value;
    }
}
