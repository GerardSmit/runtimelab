// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The storage of the DS code overlay backend: banks.bin in the game's own NitroFS image,
// read independently of any filesystem mount.

#include <stdbool.h>
#include <stdint.h>
#include <calico/nds/nitrorom.h>
#include "overlays.h"

static NitroRom* rom;
static int file;
static unsigned length;

bool overlay_read(uint32_t offset, uint32_t size, void* dest)
{
    if (!rom)
    {
        rom = nitroromGetSelf();
        if (!rom)
            return false;
        file = nitroromResolvePath(rom, NITROROM_ROOT_DIR, "banks.bin");
        if (file < 0 || file >= rom->num_files)
            return false;
        length = nitroromGetFileSize(rom, file);
    }
    return offset <= length && size <= length - offset &&
           nitroromReadFile(rom, file, offset, dest, size);
}

_Noreturn void overlay_fail(unsigned reason)
{
    overlay_fault = reason;
    for (;;)
        __asm__ volatile ("nop");
}
