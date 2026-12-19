// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// SD card support for NativeAOT smoke tests using libctru's newlib device.
#include <pal_io.h>
#include <fcntl.h>
#include <sys/stat.h>
#include <pthread.h>

int32_t SystemNative_ConvertErrorPlatformToPal(int32_t e) { return ConvertErrorPlatformToPal(e); }
int32_t SystemNative_ConvertErrorPalToPlatform(int32_t e) { return ConvertErrorPalToPlatform(e); }
const char* SystemNative_StrErrorR(int32_t e, char* buf, int32_t n) { return StrErrorR(e, buf, n); }

// libctru mounts a single-user filesystem without symlinks or POSIX locks.
uint32_t SystemNative_GetEUid(void) { return 0; }
uint32_t SystemNative_GetEGid(void) { return 0; }
int32_t SystemNative_GetGroups(int32_t n, uint32_t* groups) { return 0; }
int32_t SystemNative_CanGetHiddenFlag(void) { return 0; }
int32_t SystemNative_LChflagsCanSetHiddenFlag(void) { return 0; }
uint32_t SystemNative_FileSystemSupportsLocking(intptr_t fd, int32_t op, int32_t writeAccess) { return 0; }
int32_t SystemNative_FLock(intptr_t fd, int32_t op) { errno = ENOTSUP; return -1; }
int32_t SystemNative_ReadLink(const char* path, char* buffer, int32_t size) { errno = EINVAL; return -1; }
int32_t SystemNative_PosixFAdvise(intptr_t fd, int64_t offset, int64_t size, int32_t advice) { return ENOTSUP; }
int32_t SystemNative_FAllocate(intptr_t fd, int64_t offset, int64_t length) { errno = ENOTSUP; return -1; }
int32_t SystemNative_FcntlGetIsNonBlocking(intptr_t fd, int32_t* value) { *value = 0; return 0; }

char* SystemNative_GetCwd(char* buffer, int32_t size)
{
    char* cwd = getcwd(buffer, size);
    if (cwd && strncmp(cwd, "sdmc:", 5) == 0)
        memmove(buffer, buffer + 5, strlen(buffer + 5) + 1);
    return cwd;
}

DIR* SystemNative_OpenDir(const char* path) { return opendir(path); }
int32_t SystemNative_CloseDir(DIR* dir) { return closedir(dir); }
int32_t SystemNative_ReadDir(DIR* dir, DirectoryEntry* output)
{
    errno = 0;
    struct dirent* item = readdir(dir);
    *output = (DirectoryEntry){0};
    if (!item)
        return errno ? errno : -1;
    output->Name = item->d_name;
    output->NameLength = strlen(item->d_name);
    return 0;
}

static int file_status(int result, struct stat* st, FileStatus* output)
{
    if (result == 0)
    {
        *output = (FileStatus){ .Mode = st->st_mode, .Size = st->st_size, .Ino = st->st_ino,
            .ATime = st->st_atime, .MTime = st->st_mtime, .CTime = st->st_ctime,
            .Dev = st->st_dev, .HardLinkCount = st->st_nlink };
    }
    return result;
}

int32_t SystemNative_Stat(const char* path, FileStatus* output)
{
    struct stat st;
    return file_status(stat(path, &st), &st, output);
}
int32_t SystemNative_LStat(const char* path, FileStatus* output) { return SystemNative_Stat(path, output); }
int32_t SystemNative_FStat(intptr_t fd, FileStatus* output)
{
    struct stat st;
    return file_status(fstat(fd, &st), &st, output);
}

intptr_t SystemNative_Open(const char* path, int32_t flags, int32_t mode)
{
    int access = flags & PAL_O_ACCESS_MODE_MASK;
    int options = access == PAL_O_RDWR ? O_RDWR : access == PAL_O_WRONLY ? O_WRONLY : O_RDONLY;
    if (flags & PAL_O_CREAT) options |= O_CREAT;
    if (flags & PAL_O_EXCL) options |= O_EXCL;
    if (flags & PAL_O_TRUNC) options |= O_TRUNC;
    return open(path, options, mode);
}
int32_t SystemNative_Close(intptr_t fd) { return close(fd); }
int32_t SystemNative_Unlink(const char* path) { return unlink(path); }
int32_t SystemNative_FSync(intptr_t fd) { return fsync(fd); }
int32_t SystemNative_FTruncate(intptr_t fd, int64_t n) { return ftruncate(fd, n); }
int64_t SystemNative_LSeek(intptr_t fd, int64_t pos, int32_t origin) { return lseek(fd, pos, origin); }
int32_t SystemNative_Read(intptr_t fd, void* buf, int32_t n) { return read(fd, buf, n); }
int32_t SystemNative_Write(intptr_t fd, const void* buf, int32_t n) { return write(fd, buf, n); }
int32_t SystemNative_ReadFromNonblocking(intptr_t fd, void* buf, int32_t n) { return read(fd, buf, n); }
int32_t SystemNative_WriteToNonblocking(intptr_t fd, const void* buf, int32_t n) { return write(fd, buf, n); }

// newlib has no pread/pwrite. Serialize positioned operations on test files.
static pthread_mutex_t positionLock = PTHREAD_MUTEX_INITIALIZER;
static int32_t positioned(intptr_t fd, void* buf, int32_t n, int64_t off, bool writing)
{
    pthread_mutex_lock(&positionLock);
    off_t saved = lseek(fd, 0, SEEK_CUR);
    int result = -1;
    if (saved != -1 && lseek(fd, off, SEEK_SET) != -1)
    {
        result = writing ? write(fd, buf, n) : read(fd, buf, n);
        int error = errno;
        if (lseek(fd, saved, SEEK_SET) == -1 && result >= 0)
            result = -1;
        else
            errno = error;
    }
    pthread_mutex_unlock(&positionLock);
    return result;
}
int32_t SystemNative_PRead(intptr_t fd, void* buf, int32_t n, int64_t off) { return positioned(fd, buf, n, off, false); }
int32_t SystemNative_PWrite(intptr_t fd, void* buf, int32_t n, int64_t off) { return positioned(fd, buf, n, off, true); }
