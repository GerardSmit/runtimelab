// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The files, the clocks and the process functions of the C library on Windows CE.
//
// Windows CE has no current directory and no console. A relative path is in the directory of the program, and what the
// program writes to the standard output and error goes to the debugger, and to a log file if the host asks for one.

#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <reent.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <time.h>
#include <unistd.h>
#include "wince.h"

static int fail(void)
{
    switch (ce_GetLastError())
    {
        case 2: case 3: case 18: case 15: case 161: errno = ENOENT; break;
        case 4: errno = EMFILE; break;
        case 5: case 19: case 32: case 33: errno = EACCES; break;
        case 6: errno = EBADF; break;
        case 8: case 14: errno = ENOMEM; break;
        case 80: case 183: errno = EEXIST; break;
        case 112: errno = ENOSPC; break;
        case 145: errno = ENOTEMPTY; break;
        case 87: case 123: errno = EINVAL; break;
        case 267: errno = ENOTDIR; break;
        default: errno = EIO; break;
    }
    return -1;
}

// Paths.

static size_t utf8(const WCHAR* text, char* result, size_t size)
{
    size_t n = 0;
    for (; *text; text++)
    {
        uint32_t c = *text;
        if (c >= 0xd800 && c < 0xdc00 && text[1] >= 0xdc00 && text[1] < 0xe000)
            c = 0x10000 + ((c - 0xd800) << 10) + (*++text - 0xdc00);
        char bytes[4];
        size_t count = c < 0x80 ? 1 : c < 0x800 ? 2 : c < 0x10000 ? 3 : 4;
        if (count == 1)
            bytes[0] = c == '\\' ? '/' : (char)c;
        else
        {
            for (size_t i = count - 1; i > 0; i--, c >>= 6)
                bytes[i] = (char)(0x80 | (c & 0x3f));
            bytes[0] = (char)((0xf00 >> count) | c);
        }
        if (n + count >= size)
            break;
        memcpy(result + n, bytes, count);
        n += count;
    }
    result[n] = 0;
    return n;
}

int wince_utf16(const char* text, WCHAR* result, size_t size)
{
    size_t n = 0;
    while (*text)
    {
        unsigned char first = (unsigned char)*text++;
        uint32_t c = first;
        int more = first < 0x80 ? 0 : first >= 0xf0 ? 3 : first >= 0xe0 ? 2 : first >= 0xc0 ? 1 : -1;
        if (more < 0)
            return -1;
        if (more)
            c = first & (0x3f >> more);
        for (; more; more--, text++)
        {
            if ((*text & 0xc0) != 0x80)
                return -1;
            c = (c << 6) | (*text & 0x3f);
        }
        if (n + 2 >= size)
            return -1;
        if (c >= 0x10000)
        {
            result[n++] = (WCHAR)(0xd7c0 + (c >> 10));
            result[n++] = (WCHAR)(0xdc00 + (c & 0x3ff));
        }
        else
            result[n++] = (WCHAR)c;
    }
    result[n] = 0;
    return (int)n;
}

void wince_module_path(char* path, size_t size)
{
    WCHAR wide[WINCE_PATH];
    if (ce_GetModuleFileNameW(NULL, wide, WINCE_PATH))
        utf8(wide, path, size);
}

static const char* directory(void)
{
    // Threads that get here at the same time write the same text.
    static char path[WINCE_PATH * 3];
    if (!path[0])
    {
        char module[sizeof(path)] = "/";
        wince_module_path(module, sizeof(module));
        char* slash = strrchr(module, '/');
        slash[slash == module] = 0;
        memcpy(path, module, sizeof(path));
    }
    return path;
}

bool wince_path(const char* path, WCHAR* result)
{
    char full[WINCE_PATH * 3];
    if (!path || !*path)
    {
        errno = path ? ENOENT : EFAULT;
        return false;
    }
    int length = path[0] == '/' || path[0] == '\\' ? snprintf(full, sizeof(full), "%s", path)
                                                     : snprintf(full, sizeof(full), "%s/%s", directory(), path);
    // Remove "." and "..", which the system does not know.
    char* out = full;
    for (const char* in = full; (size_t)length < sizeof(full) && *in;)
    {
        while (*in == '/' || *in == '\\')
            in++;
        const char* end = in;
        while (*end && *end != '/' && *end != '\\')
            end++;
        size_t size = end - in;
        if (size == 2 && in[0] == '.' && in[1] == '.')
        {
            while (out > full && *--out != '\\')
                ;
        }
        else if (size && !(size == 1 && in[0] == '.'))
        {
            *out++ = '\\';
            memmove(out, in, size);
            out += size;
        }
        in = end;
    }
    if (out == full)
        *out++ = '\\';
    *out = 0;
    if ((size_t)length >= sizeof(full) || wince_utf16(full, result, WINCE_PATH) < 0)
    {
        errno = ENAMETOOLONG;
        return false;
    }
    return true;
}

char* getcwd(char* buffer, size_t size)
{
    const char* path = directory();
    if (strlen(path) >= size)
    {
        errno = ERANGE;
        return NULL;
    }
    return strcpy(buffer, path);
}

__attribute__((weak)) void wince_show_output(const char* text, size_t length);

// Files. The descriptors 0, 1 and 2 are the standard streams.

#define FILES 64
static HANDLE files[FILES];
static volatile int32_t used[FILES]; // 0: free, 1: a file, 2: a socket, 3: about to be opened or closed.

static HANDLE handleOf(int fd)
{
    if (fd >= 3 && fd < FILES && used[fd] == 1)
        return files[fd];
    errno = EBADF;
    return NULL;
}

static int reserve(void)
{
    for (int fd = 3; fd < FILES; fd++)
    {
        if (ce_InterlockedCompareExchange(&used[fd], 3, 0) == 0)
            return fd;
    }
    errno = EMFILE;
    return -1;
}

int wince_new_socket(HANDLE socket)
{
    int fd = reserve();
    if (fd >= 0)
    {
        files[fd] = socket;
        used[fd] = 2;
    }
    return fd;
}

HANDLE wince_socket(int fd)
{
    if (fd >= 3 && fd < FILES && used[fd] == 2)
        return files[fd];
    errno = fd >= 0 && fd < FILES && (fd < 3 || used[fd] == 1) ? ENOTSOCK : EBADF;
    return NULL;
}

int open(const char* path, int flags, ...)
{
    WCHAR wide[WINCE_PATH];
    if (!wince_path(path, wide))
        return -1;
    int fd = reserve();
    if (fd < 0)
        return -1;
    int mode = flags & O_ACCMODE;
    uint32_t access = mode == O_RDONLY ? 0x80000000u : mode == O_WRONLY ? 0x40000000u : 0xc0000000u;
    uint32_t disposition = (flags & (O_CREAT | O_EXCL)) == (O_CREAT | O_EXCL) ? 1 : (flags & (O_CREAT | O_TRUNC)) == (O_CREAT | O_TRUNC) ? 2
                         : (flags & O_CREAT) ? 4 : (flags & O_TRUNC) ? 5 : 3;
    HANDLE file = ce_CreateFileW(wide, access, 3, NULL, disposition, 0x80, NULL);
    if (file == CE_INVALID_HANDLE)
    {
        fail();
        used[fd] = 0;
        return -1;
    }
    files[fd] = file;
    used[fd] = 1;
    if (flags & O_APPEND)
        ce_SetFilePointer(file, 0, NULL, 2);
    return fd;
}

int close(int fd)
{
    if (fd >= 0 && fd < 3)
        return 0;
    if (wince_close_socket && fd >= 0 && fd < FILES && ce_InterlockedCompareExchange(&used[fd], 3, 2) == 2)
    {
        int closed = wince_close_socket(files[fd]);
        used[fd] = 0;
        return closed;
    }
    HANDLE file = handleOf(fd);
    if (!file)
        return -1;
    int result = ce_CloseHandle(file) ? 0 : fail();
    used[fd] = 0;
    return result;
}

ssize_t read(int fd, void* buffer, size_t size)
{
    if (fd == 0)
        return 0;
    HANDLE file = handleOf(fd);
    uint32_t count = 0;
    if (!file)
        return -1;
    return ce_ReadFile(file, buffer, size, &count, NULL) ? (ssize_t)count : fail();
}

ssize_t write(int fd, const void* buffer, size_t size)
{
    if (fd == 1 || fd == 2)
    {
        wince_debug_output(buffer, size);
        if (wince_show_output)
            wince_show_output(buffer, size);
        return size;
    }
    HANDLE file = handleOf(fd);
    uint32_t count = 0;
    if (!file)
        return -1;
    return ce_WriteFile(file, buffer, size, &count, NULL) ? (ssize_t)count : fail();
}

off_t lseek(int fd, off_t offset, int whence)
{
    HANDLE file = handleOf(fd);
    if (!file)
        return -1;
    uint32_t position = ce_SetFilePointer(file, offset, NULL, whence);
    return position == 0xffffffffu ? fail() : (off_t)position;
}

int ftruncate(int fd, off_t size)
{
    off_t position = lseek(fd, 0, SEEK_CUR);
    if (position < 0 || lseek(fd, size, SEEK_SET) < 0)
        return -1;
    int result = ce_SetEndOfFile(handleOf(fd)) ? 0 : fail();
    ce_SetFilePointer(handleOf(fd), position, NULL, SEEK_SET);
    return result;
}

int fsync(int fd)
{
    HANDLE file = handleOf(fd);
    return !file ? -1 : ce_FlushFileBuffers(file) ? 0 : fail();
}

// 1601-01-01 to 1970-01-01 in units of 100 ns.
#define EPOCH 116444736000000000ull

static time_t unixTime(ce_filetime time)
{
    uint64_t value = ((uint64_t)time.high << 32) | time.low;
    return value < EPOCH ? 0 : (time_t)((value - EPOCH) / 10000000);
}

int stat(const char* path, struct stat* result)
{
    WCHAR wide[WINCE_PATH];
    if (!wince_path(path, wide))
        return -1;
    memset(result, 0, sizeof(*result));
    result->st_nlink = 1;
    if (!wide[1])
    {
        result->st_mode = S_IFDIR | 0777; // FindFirstFile does not find the root.
        return 0;
    }
    if (ce_GetFileAttributesW(wide) == 0xffffffffu)
        return fail();
    ce_finddata data;
    HANDLE find = ce_FindFirstFileW(wide, &data);
    if (find == CE_INVALID_HANDLE)
        return fail();
    ce_FindClose(find);
    result->st_mode = (data.attributes & 0x10 ? S_IFDIR | 0111 : S_IFREG) | (data.attributes & 1 ? 0444 : 0666);
    result->st_size = (off_t)data.sizeLow;
    result->st_atime = unixTime(data.access);
    result->st_mtime = unixTime(data.write);
    result->st_ctime = unixTime(data.creation);
    // FileStream compares the inodes to find that two paths are the same file.
    result->st_ino = (ino_t)data.oid;
    return 0;
}

int lstat(const char* path, struct stat* result) { return stat(path, result); }

int fstat(int fd, struct stat* result)
{
    memset(result, 0, sizeof(*result));
    result->st_nlink = 1;
    if (fd >= 0 && fd < 3)
    {
        result->st_mode = S_IFCHR | 0666;
        return 0;
    }
    HANDLE file = handleOf(fd);
    if (!file)
        return -1;
    result->st_mode = S_IFREG | 0666;
    result->st_size = (off_t)ce_GetFileSize(file, NULL);
    return 0;
}

int unlink(const char* path) { WCHAR w[WINCE_PATH]; return !wince_path(path, w) ? -1 : ce_DeleteFileW(w) ? 0 : fail(); }
int mkdir(const char* path, mode_t mode) { (void)mode; WCHAR w[WINCE_PATH]; return !wince_path(path, w) ? -1 : ce_CreateDirectoryW(w, NULL) ? 0 : fail(); }
int rmdir(const char* path) { WCHAR w[WINCE_PATH]; return !wince_path(path, w) ? -1 : ce_RemoveDirectoryW(w) ? 0 : fail(); }

int rename(const char* from, const char* to)
{
    WCHAR wideFrom[WINCE_PATH], wideTo[WINCE_PATH];
    if (!wince_path(from, wideFrom) || !wince_path(to, wideTo))
        return -1;
    // rename replaces a file, and MoveFile does not.
    uint32_t attributes = ce_GetFileAttributesW(wideTo);
    if (attributes != 0xffffffffu && !(attributes & 0x10))
        ce_DeleteFileW(wideTo);
    return ce_MoveFileW(wideFrom, wideTo) ? 0 : fail();
}

int isatty(int fd) { (void)fd; errno = ENOTTY; return 0; }

// newlib calls these for stdio.
_ssize_t _read_r(struct _reent* r, int fd, void* buffer, size_t size) { (void)r; return read(fd, buffer, size); }
_ssize_t _write_r(struct _reent* r, int fd, const void* buffer, size_t size) { (void)r; return write(fd, buffer, size); }
_off_t _lseek_r(struct _reent* r, int fd, _off_t offset, int whence) { (void)r; return lseek(fd, offset, whence); }
int _close_r(struct _reent* r, int fd) { (void)r; return close(fd); }
int _fstat_r(struct _reent* r, int fd, struct stat* result) { (void)r; return fstat(fd, result); }
int _isatty_r(struct _reent* r, int fd) { (void)r; return isatty(fd); }
int _open_r(struct _reent* r, const char* path, int flags, int mode) { (void)r; return open(path, flags, mode); }

// The output for the developer.

void wince_debug_output(const char* text, size_t length)
{
    static ce_lock lock;
    static volatile int32_t state;
    static HANDLE log;
    static char line[200];
    static size_t used;
    while (state != 2)
    {
        if (ce_InterlockedCompareExchange(&state, 1, 0) == 0)
        {
            ce_InitializeCriticalSection(&lock);
            WCHAR wide[WINCE_PATH];
            if (wince_log_file && wince_path(wince_log_file, wide))
                log = ce_CreateFileW(wide, 0x40000000, 1, NULL, 2, 0x80, NULL);
            ce_InterlockedCompareExchange(&state, 2, 1);
        }
        else if (state != 2)
            ce_Sleep(1);
    }
    ce_EnterCriticalSection(&lock);
    if (log && log != CE_INVALID_HANDLE)
    {
        uint32_t count;
        ce_WriteFile(log, text, length, &count, NULL);
        ce_FlushFileBuffers(log); // So that the file has the output of a program that stops in an error.
    }
    // OutputDebugString gets whole lines, or as much as fits.
    for (size_t i = 0; i < length; i++)
    {
        line[used++] = text[i];
        if (text[i] == '\n' || used == sizeof(line) - 1)
        {
            WCHAR wide[sizeof(line)];
            for (size_t n = 0; n < used; n++)
                wide[n] = (unsigned char)line[n];
            line[used] = 0;
            WCHAR text16[sizeof(line)];
            wide[used] = 0;
            ce_OutputDebugStringW(wince_utf16(line, text16, sizeof(line)) >= 0 ? text16 : wide);
            used = 0;
        }
    }
    ce_LeaveCriticalSection(&lock);
}

// Clocks.

static ce_lock clockLock;
static uint64_t frequency;

__attribute__((constructor(101))) static void initialize(void)
{
    ce_InitializeCriticalSection(&clockLock);
    ce_filetime value = {0, 0};
    // Some devices only count milliseconds here, as GetTickCount does.
    if (ce_QueryPerformanceFrequency(&value))
        frequency = ((uint64_t)value.high << 32) | value.low;
}

// The milliseconds since the start of the device. GetTickCount starts again at 0 after 49 days.
static uint64_t ticks(void)
{
    static uint32_t last, turns;
    ce_EnterCriticalSection(&clockLock);
    uint32_t now = ce_GetTickCount();
    if (now < last)
        turns++;
    last = now;
    uint64_t result = ((uint64_t)turns << 32) | now;
    ce_LeaveCriticalSection(&clockLock);
    return result;
}

int clock_gettime(clockid_t clock, struct timespec* result)
{
    if (clock == CLOCK_MONOTONIC)
    {
        ce_filetime value;
        if (frequency > 1000 && ce_QueryPerformanceCounter(&value))
        {
            uint64_t count = ((uint64_t)value.high << 32) | value.low;
            result->tv_sec = (time_t)(count / frequency);
            result->tv_nsec = (long)(count % frequency * 1000000000u / frequency);
            return 0;
        }
        uint64_t now = ticks();
        result->tv_sec = (time_t)(now / 1000);
        result->tv_nsec = (long)(now % 1000) * 1000000;
        return 0;
    }
    if (clock != CLOCK_REALTIME)
    {
        errno = EINVAL;
        return -1;
    }

    // The clock of many devices only counts seconds. Take it once, count the milliseconds from there, and take it
    // again when the two differ by more, because the user changed the time.
    static int64_t offset;
    static bool known;
    ce_systemtime system;
    ce_filetime file;
    ce_GetSystemTime(&system);
    ce_SystemTimeToFileTime(&system, &file);
    int64_t now = (int64_t)(((((uint64_t)file.high << 32) | file.low) - EPOCH) / 10000);
    int64_t tick = (int64_t)ticks();
    ce_EnterCriticalSection(&clockLock);
    int64_t difference = now - (tick + offset);
    if (!known || difference > 1500 || difference < -1500)
    {
        offset = now - tick;
        known = true;
    }
    int64_t milliseconds = tick + offset;
    ce_LeaveCriticalSection(&clockLock);
    result->tv_sec = (time_t)(milliseconds / 1000);
    result->tv_nsec = (long)(milliseconds % 1000) * 1000000;
    return 0;
}

int clock_getres(clockid_t clock, struct timespec* result)
{
    (void)clock;
    *result = (struct timespec){0, clock == CLOCK_MONOTONIC && frequency > 1000 ? (long)(1000000000u / frequency) : 1000000};
    return 0;
}

int gettimeofday(struct timeval* result, void* zone)
{
    (void)zone;
    struct timespec now;
    clock_gettime(CLOCK_REALTIME, &now);
    result->tv_sec = now.tv_sec;
    result->tv_usec = now.tv_nsec / 1000;
    return 0;
}

int nanosleep(const struct timespec* time, struct timespec* left)
{
    // The system rounds down to its tick, and a sleep must not be shorter than asked.
    uint64_t milliseconds = (uint64_t)time->tv_sec * 1000 + (time->tv_nsec + 999999) / 1000000;
    for (; milliseconds > 0x7fffffff; milliseconds -= 0x7fffffff)
        ce_Sleep(0x7fffffff);
    ce_Sleep((uint32_t)milliseconds);
    if (left)
        *left = (struct timespec){0, 0};
    return 0;
}

int usleep(useconds_t time) { ce_Sleep((time + 999) / 1000); return 0; }
unsigned sleep(unsigned seconds) { ce_Sleep(seconds * 1000); return 0; }
int getentropy(void* buffer, size_t length) { return ce_CeGenRandom(length, buffer) ? 0 : (errno = EIO, -1); }
// CE 4 and 5 count no processor time for a process, so this is the time since the start of the device.
clock_t clock(void) { return (clock_t)(ticks() * CLOCKS_PER_SEC / 1000); }
int getpid(void) { return 1; }
int _getpid_r(struct _reent* r) { (void)r; return 1; }
int kill(int pid, int signal) { (void)pid; _exit(128 + signal); }
int _kill_r(struct _reent* r, int pid, int signal) { (void)r; return kill(pid, signal); }

// Directories.

struct wince_directory { HANDLE find; bool more; ce_finddata data; struct dirent entry; };

DIR* opendir(const char* path)
{
    WCHAR wide[WINCE_PATH];
    struct stat info;
    if (stat(path, &info) || !wince_path(path, wide))
        return NULL;
    size_t length = 0;
    while (wide[length])
        length++;
    if (!S_ISDIR(info.st_mode) || length + 3 > WINCE_PATH)
    {
        errno = S_ISDIR(info.st_mode) ? ENAMETOOLONG : ENOTDIR;
        return NULL;
    }
    if (!length || wide[length - 1] != '\\')
        wide[length++] = '\\';
    wide[length++] = '*';
    wide[length] = 0;
    DIR* dir = malloc(sizeof(DIR));
    if (!dir)
        return NULL;
    dir->find = ce_FindFirstFileW(wide, &dir->data);
    dir->more = dir->find != CE_INVALID_HANDLE; // An empty directory has no first file.
    return dir;
}

struct dirent* readdir(DIR* dir)
{
    if (!dir->more)
        return NULL;
    dir->entry.d_type = dir->data.attributes & 0x10 ? DT_DIR : DT_REG;
    utf8(dir->data.name, dir->entry.d_name, sizeof(dir->entry.d_name));
    dir->more = ce_FindNextFileW(dir->find, &dir->data) != 0;
    return &dir->entry;
}

int closedir(DIR* dir)
{
    if (dir->find != CE_INVALID_HANDLE)
        ce_FindClose(dir->find);
    free(dir);
    return 0;
}
