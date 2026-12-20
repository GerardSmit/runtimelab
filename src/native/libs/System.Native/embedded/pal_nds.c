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

// FileStatus and DirectoryEntry from pal_io.h.
typedef struct
{
    int32_t Flags, Mode;
    uint32_t Uid, Gid;
    int64_t Size, ATime, ATimeNsec, MTime, MTimeNsec, CTime, CTimeNsec;
    int64_t BirthTime, BirthTimeNsec, Dev, RDev, Ino;
    uint32_t UserFlags, HardLinkCount;
} FileStatus;

typedef struct
{
    const char* Name;
    int32_t NameLength, InodeType;
} DirectoryEntry;

// Low bytes of the stable PAL error numbers from pal_error_common.h.
static const struct { int code; int pal; } errors[] =
{
    {EACCES, 2}, {EAGAIN, 6}, {EBADF, 8}, {EBUSY, 10}, {EEXIST, 20},
    {EFAULT, 21}, {EFBIG, 22}, {EINTR, 27}, {EINVAL, 28}, {EIO, 29},
    {EISDIR, 31}, {EMFILE, 33}, {ENAMETOOLONG, 37}, {ENFILE, 41},
    {ENODEV, 44}, {ENOENT, 45}, {ENOMEM, 49}, {ENOSPC, 52}, {ENOSYS, 55},
    {ENOTDIR, 57}, {ENOTEMPTY, 58}, {ENOTSUP, 61}, {EOPNOTSUPP, 61},
    {ENXIO, 63}, {EOVERFLOW, 64}, {EPERM, 66}, {EPIPE, 67}, {ERANGE, 71},
    {EROFS, 72}, {ESPIPE, 73}, {EXDEV, 79}
};

PALEXPORT int32_t SystemNative_ConvertErrorPlatformToPal(int32_t code)
{
    if (!code) return 0;
    for (size_t i = 0; i < sizeof(errors)/sizeof(errors[0]); i++)
        if (errors[i].code == code) return 0x10000 + errors[i].pal;
    return 0x1ffff;
}

PALEXPORT int32_t SystemNative_ConvertErrorPalToPlatform(int32_t pal)
{
    if (!pal) return 0;
    for (size_t i = 0; i < sizeof(errors)/sizeof(errors[0]); i++)
        if (0x10000 + errors[i].pal == pal) return errors[i].code;
    return EINVAL;
}

PALEXPORT const char* SystemNative_StrErrorR(int32_t code, char* buffer, int32_t size)
{
    if (!buffer || size <= 0) return NULL;
    const char* text = strerror(code);
    if (!text) text = "Unknown error";
    size_t n = strlen(text);
    size_t copy = n < (size_t)size ? n : (size_t)size - 1;
    memcpy(buffer, text, copy);
    buffer[copy] = 0;
    return n == copy ? buffer : NULL;
}

static int fail(int code)
{
    errno = code;
    return -1;
}

PALEXPORT intptr_t SystemNative_Open(const char* path, int32_t flags, int32_t mode)
{
    // PAL_O_CLOEXEC and PAL_O_NOFOLLOW are implicit (no exec or symlinks).
    if ((flags & 15) > 2 || (flags & ~0x2ff)) return fail(EINVAL);
    int native = (flags & 15) == 2 ? O_RDWR : (flags & 15) == 1 ? O_WRONLY : O_RDONLY;
    if (flags & 0x20) native |= O_CREAT;
    if (flags & 0x40) native |= O_EXCL;
    if (flags & 0x80) native |= O_TRUNC;
    int fd;
    do { fd = open(path, native, mode); } while (fd < 0 && errno == EINTR);
    return fd;
}

PALEXPORT int32_t SystemNative_Close(intptr_t fd) { return close((int)fd); }
PALEXPORT int32_t SystemNative_Unlink(const char* path) { return unlink(path); }

PALEXPORT int32_t SystemNative_Read(intptr_t fd, void* buffer, int32_t size)
{
    if (size < 0) return fail(EINVAL);
    ssize_t result;
    do { result = read((int)fd, buffer, (size_t)size); } while (result < 0 && errno == EINTR);
    return (int32_t)result;
}

PALEXPORT int32_t SystemNative_ReadFromNonblocking(intptr_t fd, void* buffer, int32_t size)
{
    return SystemNative_Read(fd, buffer, size);
}

PALEXPORT int32_t SystemNative_Write(intptr_t fd, const void* buffer, int32_t size)
{
    if (size < 0) return fail(EINVAL);
    ssize_t result;
    do { result = write((int)fd, buffer, (size_t)size); } while (result < 0 && errno == EINTR);
    return (int32_t)result;
}

PALEXPORT int64_t SystemNative_LSeek(intptr_t fd, int64_t offset, int32_t whence)
{
    if (whence < 0 || whence > 2) return fail(EINVAL);
    if ((off_t)offset != offset) return fail(EOVERFLOW);
    return lseek((int)fd, (off_t)offset, whence == 0 ? SEEK_SET : whence == 1 ? SEEK_CUR : SEEK_END);
}

PALEXPORT int32_t SystemNative_PRead(intptr_t fd, void* buffer, int32_t size, int64_t offset)
{
    if (offset < 0 || size < 0) return fail(EINVAL);
    off_t pos = lseek((int)fd, 0, SEEK_CUR);
    if (pos < 0 || SystemNative_LSeek(fd, offset, 0) < 0) return -1;
    int32_t n = SystemNative_Read(fd, buffer, size);
    int saved = errno;
    if (lseek((int)fd, pos, SEEK_SET) < 0) return -1;
    errno = saved;
    return n;
}

PALEXPORT int32_t SystemNative_FTruncate(intptr_t fd, int64_t length)
{
    if (length < 0) return fail(EINVAL);
    if ((off_t)length != length) return fail(EOVERFLOW);
    return ftruncate((int)fd, (off_t)length);
}

static void status(FileStatus* output, const struct stat* s)
{
    *output = (FileStatus){.Mode = s->st_mode, .Uid = s->st_uid, .Gid = s->st_gid,
        .Size = s->st_size, .ATime = s->st_atime, .MTime = s->st_mtime, .CTime = s->st_ctime,
        .Dev = s->st_dev, .RDev = s->st_rdev, .Ino = s->st_ino, .HardLinkCount = s->st_nlink};
}

PALEXPORT int32_t SystemNative_Stat(const char* path, FileStatus* output)
{
    struct stat s;
    if (stat(path, &s)) return -1;
    status(output, &s);
    return 0;
}

PALEXPORT int32_t SystemNative_LStat(const char* path, FileStatus* output) { return SystemNative_Stat(path, output); }

PALEXPORT int32_t SystemNative_FStat(intptr_t fd, FileStatus* output)
{
    struct stat s;
    if (fstat((int)fd, &s)) return -1;
    status(output, &s);
    return 0;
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

PALEXPORT char* SystemNative_GetCwd(char* buffer, int32_t size)
{
    if (size > 0) return getcwd(buffer, (size_t)size);
    errno = EINVAL;
    return NULL;
}

PALEXPORT int32_t SystemNative_FcntlGetIsNonBlocking(intptr_t fd, int32_t* result)
{
    if (!result) return SystemNative_ConvertErrorPlatformToPal(EFAULT);
    *result = 0;
    struct stat s;
    return fstat((int)fd, &s);
}

// FAT and NitroFS have no POSIX locks, links, users or preallocation.
PALEXPORT uint32_t SystemNative_FileSystemSupportsLocking(intptr_t fd, int32_t operation, int32_t writeAccess)
{
    (void)fd; (void)operation; (void)writeAccess;
    return 0;
}

PALEXPORT int32_t SystemNative_FLock(intptr_t fd, int32_t operation)
{
    (void)fd; (void)operation;
    return fail(ENOTSUP);
}

PALEXPORT int32_t SystemNative_FAllocate(intptr_t fd, int64_t offset, int64_t length)
{
    (void)fd; (void)offset; (void)length;
    return fail(EOPNOTSUPP);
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
    return stat(path, &s) ? -1 : fail(EINVAL);
}

PALEXPORT int32_t SystemNative_CanGetHiddenFlag(void) { return 0; }
PALEXPORT int32_t SystemNative_LChflagsCanSetHiddenFlag(void) { return 0; }
PALEXPORT uint32_t SystemNative_GetEUid(void) { return 0; }
PALEXPORT uint32_t SystemNative_GetEGid(void) { return 0; }
PALEXPORT int32_t SystemNative_GetGroups(int32_t count, uint32_t* groups)
{
    (void)groups;
    return count < 0 ? fail(EINVAL) : 0;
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
