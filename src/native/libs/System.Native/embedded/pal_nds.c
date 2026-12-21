// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Single-threaded DS devoptab filesystems. The host mounts the devices it needs.
// The Unix PAL headers depend on poll.h and netdb.h, absent from devkitARM.
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

#include "pal_compiler.h"

// DirectoryEntry from pal_io.h. The services that the other consoles share are in pal_io.c.
typedef struct
{
    const char* Name;
    int32_t NameLength, InodeType;
} DirectoryEntry;

static int ds_fail(int code)
{
    errno = code;
    return -1;
}

PALEXPORT int32_t SystemNative_FTruncate(intptr_t fd, int64_t length)
{
    if (length < 0) return ds_fail(EINVAL);
    if ((off_t)length != length) return ds_fail(EOVERFLOW);
    return ftruncate((int)fd, (off_t)length);
}

PALEXPORT DIR* SystemNative_OpenDir(const char* path) { return opendir(path); }
PALEXPORT int32_t SystemNative_CloseDir(DIR* dir) { return closedir(dir); }

PALEXPORT int32_t SystemNative_ReadDir(DIR* dir, DirectoryEntry* output)
{
    *output = (DirectoryEntry){0};
    errno = 0;
    struct dirent* entry = readdir(dir);
    if (!entry) return errno ? errno : -1;
    *output = (DirectoryEntry){entry->d_name, (int32_t)strlen(entry->d_name), entry->d_type};
    return 0;
}

// FAT and NitroFS have no POSIX locks, links, users or preallocation.
PALEXPORT uint32_t SystemNative_FileSystemSupportsLocking(intptr_t fd, int32_t operation, int32_t writeAccess)
{
    (void)fd; (void)operation; (void)writeAccess;
    return 0;
}

PALEXPORT int32_t SystemNative_FAllocate(intptr_t fd, int64_t offset, int64_t length)
{
    (void)fd; (void)offset; (void)length;
    return ds_fail(EOPNOTSUPP);
}

PALEXPORT int32_t SystemNative_PosixFAdvise(intptr_t fd, int64_t offset, int64_t length, int32_t advice)
{
    (void)fd; (void)offset; (void)length; (void)advice;
    return ENOTSUP;
}

PALEXPORT int32_t SystemNative_ReadLink(const char* path, char* buffer, int32_t size)
{
    (void)buffer; (void)size;
    struct stat s;
    return stat(path, &s) ? -1 : ds_fail(EINVAL);
}

PALEXPORT int32_t SystemNative_CanGetHiddenFlag(void) { return 0; }
PALEXPORT int32_t SystemNative_LChflagsCanSetHiddenFlag(void) { return 0; }
PALEXPORT uint32_t SystemNative_GetEGid(void) { return 0; }
PALEXPORT int32_t SystemNative_GetGroups(int32_t count, uint32_t* groups)
{
    (void)groups;
    return count < 0 ? ds_fail(EINVAL) : 0;
}

PALEXPORT char* SystemNative_GetProcessPath(void)
{
    errno = ENOTSUP;
    return NULL;
}

// No shared object loader. A host may supply a static symbol registry instead.
__attribute__((weak)) PALEXPORT void* SystemNative_LoadLibrary(const char* name)
{
    (void)name;
    errno = ENOTSUP;
    return NULL;
}

__attribute__((weak)) PALEXPORT void* SystemNative_GetProcAddress(void* handle, const char* name)
{
    (void)handle; (void)name;
    errno = ENOTSUP;
    return NULL;
}

__attribute__((weak)) PALEXPORT void* SystemNative_GetLoadLibraryError(void) { return (void*)"DS supports static linking only"; }
__attribute__((weak)) PALEXPORT void SystemNative_FreeLibrary(void* handle) { (void)handle; }
