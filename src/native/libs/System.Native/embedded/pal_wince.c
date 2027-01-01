// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The file services of Windows CE on its C layer (eng/embedded/wince/sdk), and the services that it lacks.
// The Unix PAL headers depend on poll.h and netdb.h, which the C library lacks.
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

#include "pal_compiler.h"
#include "../../../../../eng/embedded/wince/sdk/wince.h"

// DirectoryEntry from pal_io.h. The services that the other consoles share are in pal_io.c.
typedef struct
{
    const char* Name;
    int32_t NameLength, InodeType;
} DirectoryEntry;

static int wince_fail(int code)
{
    errno = code;
    return -1;
}

PALEXPORT int32_t SystemNative_FTruncate(intptr_t fd, int64_t length)
{
    if (length < 0) return wince_fail(EINVAL);
    if ((off_t)length != length) return wince_fail(EOVERFLOW);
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
    return size < 0 ? wince_fail(EINVAL) : (int32_t)write((int)fd, buffer, (size_t)size);
}

PALEXPORT int32_t SystemNative_PWrite(intptr_t fd, void* buffer, int32_t size, int64_t offset)
{
    if (offset < 0 || size < 0) return wince_fail(EINVAL);
    if ((off_t)offset != offset) return wince_fail(EOVERFLOW);
    off_t position = lseek((int)fd, 0, SEEK_CUR);
    if (position < 0 || lseek((int)fd, (off_t)offset, SEEK_SET) < 0) return -1;
    int32_t result = (int32_t)write((int)fd, buffer, (size_t)size);
    int saved = errno;
    if (lseek((int)fd, position, SEEK_SET) < 0) return -1;
    errno = saved;
    return result;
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
            if (written <= 0) return written ? -1 : wince_fail(ENOSPC);
            done += written;
        }
    }
}

// The caller copies the file instead.
PALEXPORT int32_t SystemNative_Link(const char* source, const char* target)
{
    (void)source; (void)target;
    return wince_fail(EOPNOTSUPP);
}

// Windows CE has no POSIX locks, links, users or preallocation.
PALEXPORT uint32_t SystemNative_FileSystemSupportsLocking(intptr_t fd, int32_t operation, int32_t writeAccess)
{
    (void)fd; (void)operation; (void)writeAccess;
    return 0;
}

PALEXPORT int32_t SystemNative_FAllocate(intptr_t fd, int64_t offset, int64_t length)
{
    (void)fd; (void)offset; (void)length;
    return wince_fail(EOPNOTSUPP);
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
    return stat(path, &s) ? -1 : wince_fail(EINVAL);
}

PALEXPORT int32_t SystemNative_CanGetHiddenFlag(void) { return 0; }
PALEXPORT int32_t SystemNative_LChflagsCanSetHiddenFlag(void) { return 0; }
PALEXPORT uint32_t SystemNative_GetEGid(void) { return 0; }
PALEXPORT int32_t SystemNative_GetGroups(int32_t count, uint32_t* groups)
{
    (void)groups;
    return count < 0 ? wince_fail(EINVAL) : 0;
}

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

PALEXPORT void* SystemNative_GetLoadLibraryError(void)
{
    static char text[40];
    snprintf(text, sizeof(text), "Windows CE error %u", (unsigned)ce_GetLastError());
    return text;
}

PALEXPORT void SystemNative_FreeLibrary(void* handle) { ce_FreeLibrary(handle); }
