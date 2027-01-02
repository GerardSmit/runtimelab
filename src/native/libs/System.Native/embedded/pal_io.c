// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The file descriptor services of the embedded platforms on their C library: the standard streams of
// System.Console and the files of the devices that the host mounts. The Unix PAL headers depend on poll.h and
// netdb.h, which the embedded platforms' C libraries lack, so this file declares the PAL types it needs.
#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

#include "pal_compiler.h"

// FileStatus from pal_io.h.
typedef struct
{
    int32_t Flags, Mode;
    uint32_t Uid, Gid;
    int64_t Size, ATime, ATimeNsec, MTime, MTimeNsec, CTime, CTimeNsec;
    int64_t BirthTime, BirthTimeNsec, Dev, RDev, Ino;
    uint32_t UserFlags, HardLinkCount;
} FileStatus;

// Low bytes of the stable PAL error numbers from pal_error_common.h.
static const struct { int16_t code; uint8_t pal; } errors[] =
{
    {EACCES, 2}, {EAGAIN, 6}, {EBADF, 8}, {EBUSY, 10}, {EEXIST, 20},
    {EFAULT, 21}, {EFBIG, 22}, {EINTR, 27}, {EINVAL, 28}, {EIO, 29},
    {EISDIR, 31}, {EMFILE, 33}, {ENAMETOOLONG, 37}, {ENFILE, 41},
    {ENODEV, 44}, {ENOENT, 45}, {ENOMEM, 49}, {ENOSPC, 52}, {ENOSYS, 55},
    {ENOTDIR, 57}, {ENOTEMPTY, 58}, {ENOTSUP, 61}, {EOPNOTSUPP, 61},
    {ENXIO, 63}, {EOVERFLOW, 64}, {EPERM, 66}, {EPIPE, 67}, {ERANGE, 71},
    {EROFS, 72}, {ESPIPE, 73}, {EXDEV, 79},
    // The errors of sockets.
    {EADDRINUSE, 3}, {EADDRNOTAVAIL, 4}, {EAFNOSUPPORT, 5}, {EALREADY, 7}, {ECONNABORTED, 13}, {ECONNREFUSED, 14},
    {ECONNRESET, 15}, {EDESTADDRREQ, 17}, {EHOSTUNREACH, 23}, {EINPROGRESS, 26}, {EISCONN, 30}, {EMSGSIZE, 35},
    {ENETDOWN, 38}, {ENETRESET, 39}, {ENETUNREACH, 40}, {ENOBUFS, 42}, {ENOPROTOOPT, 51}, {ENOTCONN, 56},
    {ENOTSOCK, 60}, {EPROTONOSUPPORT, 69}, {EPROTOTYPE, 70}, {ETIMEDOUT, 77}, {EPFNOSUPPORT, 96}, {EHOSTDOWN, 112}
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

// In pal_networking.c, which only apps with sockets link.
__attribute__((weak)) void EmbeddedSocketClosing(int fd);

PALEXPORT int32_t SystemNative_Close(intptr_t fd)
{
    if (EmbeddedSocketClosing) EmbeddedSocketClosing((int)fd);
    return close((int)fd);
}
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

PALEXPORT int32_t SystemNative_PWrite(intptr_t fd, void* buffer, int32_t size, int64_t offset)
{
    if (offset < 0 || size < 0) return fail(EINVAL);
    off_t pos = lseek((int)fd, 0, SEEK_CUR);
    if (pos < 0 || SystemNative_LSeek(fd, offset, 0) < 0) return -1;
    int32_t n = SystemNative_Write(fd, buffer, size);
    int saved = errno;
    if (lseek((int)fd, pos, SEEK_SET) < 0) return -1;
    errno = saved;
    return n;
}

// IOVector from pal_io.h.
typedef struct
{
    uint8_t* Base;
    uintptr_t Count;
} IOVector;

typedef int32_t (*Transfer)(intptr_t fd, void* buffer, int32_t size, int64_t offset);

static int64_t transferVectors(Transfer transfer, intptr_t fd, IOVector* vectors, int32_t count, int64_t offset)
{
    int64_t total = 0;
    for (int32_t i = 0; i < count; i++)
    {
        int32_t size = vectors[i].Count > INT32_MAX ? INT32_MAX : (int32_t)vectors[i].Count;
        int32_t done = transfer(fd, vectors[i].Base, size, offset + total);
        if (done < 0) return total ? total : -1;
        total += done;
        if (done < size) break;
    }
    return total;
}

static int32_t readNext(intptr_t fd, void* buffer, int32_t size, int64_t offset)
{
    (void)offset;
    return SystemNative_Read(fd, buffer, size);
}

static int32_t writeNext(intptr_t fd, void* buffer, int32_t size, int64_t offset)
{
    (void)offset;
    return SystemNative_Write(fd, buffer, size);
}

PALEXPORT int64_t SystemNative_PReadV(intptr_t fd, IOVector* vectors, int32_t count, int64_t offset)
{
    return transferVectors(SystemNative_PRead, fd, vectors, count, offset);
}

PALEXPORT int64_t SystemNative_PWriteV(intptr_t fd, IOVector* vectors, int32_t count, int64_t offset)
{
    return transferVectors(SystemNative_PWrite, fd, vectors, count, offset);
}

PALEXPORT int64_t SystemNative_ReadV(intptr_t fd, IOVector* vectors, int32_t count)
{
    return transferVectors(readNext, fd, vectors, count, 0);
}

PALEXPORT int64_t SystemNative_WriteV(intptr_t fd, IOVector* vectors, int32_t count)
{
    return transferVectors(writeNext, fd, vectors, count, 0);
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

// The file systems of the consoles have no POSIX locks.
PALEXPORT int32_t SystemNative_FLock(intptr_t fd, int32_t operation)
{
    (void)fd; (void)operation;
    return fail(ENOTSUP);
}

PALEXPORT uint32_t SystemNative_GetEUid(void) { return 0; }

// Passwd from pal_uid.h. The consoles have no users.
typedef struct
{
    char* Name;
    char* Password;
    uint32_t UserId;
    uint32_t GroupId;
    char* UserInfo;
    char* HomeDirectory;
    char* Shell;
} Passwd;

PALEXPORT int32_t SystemNative_GetPwUidR(uint32_t uid, Passwd* pwd, char* buf, int32_t buflen)
{
    (void)uid; (void)buf;
    if (buflen < 0) return EINVAL;
    memset(pwd, 0, sizeof(*pwd));
    return -1; // Not found.
}

// PollEvent from pal_io_common.h. The standard streams and files of the consoles never block, so every
// descriptor is ready for what the caller asks.
typedef struct
{
    int32_t FileDescriptor;
    int16_t Events;
    int16_t TriggeredEvents;
} PollEvent;

__attribute__((weak)) int32_t EmbeddedSocketPoll(PollEvent* pollEvents, uint32_t eventCount, int32_t milliseconds, uint32_t* triggered);

PALEXPORT int32_t SystemNative_Poll(PollEvent* pollEvents, uint32_t eventCount, int32_t milliseconds, uint32_t* triggered)
{
    if (EmbeddedSocketPoll) return EmbeddedSocketPoll(pollEvents, eventCount, milliseconds, triggered);
    if (pollEvents == NULL || triggered == NULL) return SystemNative_ConvertErrorPlatformToPal(EFAULT);
    for (uint32_t i = 0; i < eventCount; i++)
        pollEvents[i].TriggeredEvents = pollEvents[i].Events;
    *triggered = eventCount;
    return 0;
}

// The terminal services of System.Console. The host connects the standard streams to its screen or debug output,
// which is no terminal, so System.Console treats them as redirected and writes the text as it is.
typedef struct
{
    uint16_t Row, Col, XPixel, YPixel;
} WinSize;

PALEXPORT int32_t SystemNative_IsATty(intptr_t fd)
{
    (void)fd;
    return 0;
}

PALEXPORT int32_t SystemNative_GetWindowSize(intptr_t fd, WinSize* windowSize)
{
    (void)fd; (void)windowSize;
    return fail(ENOTSUP);
}

PALEXPORT int32_t SystemNative_InitializeTerminalAndSignalHandling(void) { return 1; }
PALEXPORT void SystemNative_UninitializeTerminal(void) { }
PALEXPORT void SystemNative_SetKeypadXmit(intptr_t fd, const char* terminfoString) { (void)fd; (void)terminfoString; }
PALEXPORT void SystemNative_SetTerminalInvalidationHandler(void (*callback)(void)) { (void)callback; }

PALEXPORT void SystemNative_GetControlCharacters(
    int32_t* controlCharacterNames, uint8_t* controlCharacterValues, int32_t controlCharacterLength,
    uint8_t* posixDisableValue)
{
    (void)controlCharacterNames;
    if (controlCharacterLength > 0) memset(controlCharacterValues, 0, (size_t)controlCharacterLength);
    *posixDisableValue = 0;
}
