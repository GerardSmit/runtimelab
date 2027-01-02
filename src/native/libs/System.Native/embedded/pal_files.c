// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// More file services, on the C library of the platform. The libraries for the network need them. The ones that every app
// needs are in pal_io.c, and the DS has its own in pal_nds.c.
// The Unix PAL headers depend on poll.h and netdb.h, which some C libraries lack.
#include <sys/types.h>
#include <dirent.h>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

#include "pal_compiler.h"

// DirectoryEntry from pal_io.h.
typedef struct
{
    const char* Name;
    int32_t NameLength, InodeType;
} DirectoryEntry;

static int Fail(int code)
{
    errno = code;
    return -1;
}

PALEXPORT int32_t SystemNative_FTruncate(intptr_t fd, int64_t length)
{
    if (length < 0) return Fail(EINVAL);
    if ((off_t)length != length) return Fail(EOVERFLOW);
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

PALEXPORT int32_t SystemNative_MkDir(const char* path, int32_t mode) { return mkdir(path, (mode_t)mode); }
PALEXPORT int32_t SystemNative_RmDir(const char* path) { return rmdir(path); }
PALEXPORT int32_t SystemNative_Rename(const char* from, const char* to) { return rename(from, to); }

PALEXPORT int32_t SystemNative_FSync(intptr_t fd) { return fsync((int)fd); }

PALEXPORT int32_t SystemNative_WriteToNonblocking(intptr_t fd, const void* buffer, int32_t size)
{
    return size < 0 ? Fail(EINVAL) : (int32_t)write((int)fd, buffer, (size_t)size);
}

PALEXPORT int32_t SystemNative_CopyFile(intptr_t source, intptr_t destination, int64_t length)
{
    (void)length;
    char buffer[4096];
    for (;;)
    {
        ssize_t count = read((int)source, buffer, sizeof(buffer));
        if (count <= 0) return (int32_t)count;
        for (ssize_t done = 0; done < count;)
        {
            ssize_t written = write((int)destination, buffer + done, (size_t)(count - done));
            if (written <= 0) return written ? -1 : Fail(ENOSPC);
            done += written;
        }
    }
}

// The caller copies the file instead.
PALEXPORT int32_t SystemNative_Link(const char* source, const char* target)
{
    (void)source; (void)target;
    return Fail(EOPNOTSUPP);
}

// There are no POSIX locks, links, users or preallocation.
PALEXPORT uint32_t SystemNative_FileSystemSupportsLocking(intptr_t fd, int32_t operation, int32_t writeAccess)
{
    (void)fd; (void)operation; (void)writeAccess;
    return 0;
}

PALEXPORT int32_t SystemNative_FAllocate(intptr_t fd, int64_t offset, int64_t length)
{
    (void)fd; (void)offset; (void)length;
    return Fail(EOPNOTSUPP);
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
    return stat(path, &s) ? -1 : Fail(EINVAL);
}

PALEXPORT int32_t SystemNative_CanGetHiddenFlag(void) { return 0; }
PALEXPORT int32_t SystemNative_LChflagsCanSetHiddenFlag(void) { return 0; }
PALEXPORT uint32_t SystemNative_GetEGid(void) { return 0; }
PALEXPORT int32_t SystemNative_GetGroups(int32_t count, uint32_t* groups)
{
    (void)groups;
    return count < 0 ? Fail(EINVAL) : 0;
}
