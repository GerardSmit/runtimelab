// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Run on the host in an empty temporary directory or on ARM9 with a NitroFS fixture.
#include <stdio.h>
#include "../../../src/native/libs/System.Native/embedded/pal_io.c"
#include "../../../src/native/libs/System.Native/embedded/pal_nds.c"
#ifdef __NDS__
#include <nds.h>
#include <filesystem.h>
#endif

#define CHECK(test) do { if (!(test)) return __LINE__; } while (0)

static int test(void)
{
    char bytes[16] = {0};
    FileStatus st;
    DirectoryEntry entry;
    CHECK(SystemNative_ConvertErrorPlatformToPal(ENOENT) == 0x1002d);
    CHECK(SystemNative_ConvertErrorPalToPlatform(0x1002d) == ENOENT);
    CHECK(!SystemNative_StrErrorR(ENOENT, bytes, 2) && !bytes[1]);
    CHECK(!SystemNative_LoadLibrary("unsupported") && SystemNative_GetLoadLibraryError());
    // The console streams are no terminal.
    CHECK(!SystemNative_IsATty(1) && SystemNative_InitializeTerminalAndSignalHandling() == 1);
    uint8_t values[2] = {1, 1}, disable = 1;
    int32_t names[2] = {0, 1};
    SystemNative_GetControlCharacters(names, values, 2, &disable);
    CHECK(!values[0] && !values[1] && !disable);
    PollEvent poll = {1, 4, 0};
    uint32_t triggered = 0;
    CHECK(!SystemNative_Poll(&poll, 1, -1, &triggered) && triggered == 1 && poll.TriggeredEvents == 4);
    Passwd passwd;
    CHECK(SystemNative_GetPwUidR(0, &passwd, bytes, sizeof(bytes)) == -1 && !passwd.Name);
#ifdef __NDS__
    CHECK(nitroFSMount(nitroromGetSelf()));
    const char* path = "nitro:/file.txt";
    const char* root = "nitro:/";
#else
    const char* path = "file.txt";
    const char* root = ".";
    CHECK(SystemNative_GetCwd(NULL, 0) == NULL && errno == EINVAL);
    intptr_t writer = SystemNative_Open(path, 0x61, 0600);
    CHECK(writer >= 0);
    CHECK(SystemNative_Write(writer, "abcdefg", 7) == 7);
    CHECK(SystemNative_FTruncate(writer, 6) == 0);
    CHECK(SystemNative_Close(writer) == 0);
#endif
    intptr_t fd = SystemNative_Open(path, 0x10, 0);
    CHECK(fd >= 0);
    CHECK(!SystemNative_FStat(fd, &st) && st.Size == 6);
    CHECK(!SystemNative_LStat(path, &st) && st.Size == 6);
    CHECK(SystemNative_Read(fd, bytes, 2) == 2 && !memcmp(bytes, "ab", 2));
    CHECK(SystemNative_PRead(fd, bytes, 2, 4) == 2 && !memcmp(bytes, "ef", 2));
    CHECK(SystemNative_LSeek(fd, 0, 1) == 2);
    CHECK(SystemNative_ReadFromNonblocking(fd, bytes, 8) == 4 && !memcmp(bytes, "cdef", 4));
    CHECK(SystemNative_Read(fd, bytes, 1) == 0);
    CHECK(SystemNative_Read(fd, bytes, -1) == -1 && errno == EINVAL);
    CHECK(SystemNative_FAllocate(fd, 0, 32) == -1 && errno == EOPNOTSUPP);
    CHECK(!SystemNative_FileSystemSupportsLocking(fd, 0, 0));
    CHECK(SystemNative_Close(fd) == 0);
    DIR* dir = SystemNative_OpenDir(root);
    CHECK(dir);
    int seen = 0, result;
    while ((result = SystemNative_ReadDir(dir, &entry)) == 0)
        if (!strcmp(entry.Name, "file.txt") && entry.NameLength == 8) seen++;
    CHECK(result == -1 && seen == 1);
    CHECK(!SystemNative_CloseDir(dir));
#ifndef __NDS__
    CHECK(!SystemNative_Unlink(path));
    CHECK(SystemNative_Open(path, 0, 0) == -1 && errno == ENOENT);
#endif
    return 0;
}

int main(void)
{
#ifdef __NDS__
    consoleDemoInit();
#endif
    int error = test();
    printf("DS PAL result %d\n", error);
#ifdef __NDS__
    for (;;) swiWaitForVBlank();
#endif
    return error;
}
