// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// BSD sockets on the Winsock of Windows CE. A socket is a file descriptor of posix.c, which close() closes.
//
// ws2.dll is loaded at the first use, because a device can lack it, and a program without sockets does not import it.

#include <errno.h>
#include <netdb.h>
#include <netinet/in.h>
#include <poll.h>
#include <stdarg.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include "wince.h"

// The error codes of Winsock.
#define WSAEWOULDBLOCK 10035
#define WSAEMSGSIZE 10040
#define SETSIZE 64
typedef struct { uint32_t count; HANDLE sockets[SETSIZE]; } ce_fdset;
typedef struct { int32_t seconds, microseconds; } ce_timeval;

#define FUNCTIONS(F) \
    F(int, WSAStartup, (uint32_t version, void* data)) \
    F(int, WSAGetLastError, (void)) \
    F(HANDLE, socket, (int family, int type, int protocol)) \
    F(int, closesocket, (HANDLE socket)) \
    F(int, bind, (HANDLE socket, const struct sockaddr* address, int length)) \
    F(int, listen, (HANDLE socket, int backlog)) \
    F(HANDLE, accept, (HANDLE socket, struct sockaddr* address, socklen_t* length)) \
    F(int, connect, (HANDLE socket, const struct sockaddr* address, int length)) \
    F(int, shutdown, (HANDLE socket, int how)) \
    F(int, recv, (HANDLE socket, void* buffer, int size, int flags)) \
    F(int, recvfrom, (HANDLE socket, void* buffer, int size, int flags, struct sockaddr* address, socklen_t* length)) \
    F(int, send, (HANDLE socket, const void* buffer, int size, int flags)) \
    F(int, sendto, (HANDLE socket, const void* buffer, int size, int flags, const struct sockaddr* address, int length)) \
    F(int, getsockname, (HANDLE socket, struct sockaddr* address, socklen_t* length)) \
    F(int, getpeername, (HANDLE socket, struct sockaddr* address, socklen_t* length)) \
    F(int, getsockopt, (HANDLE socket, int level, int name, void* value, socklen_t* length)) \
    F(int, setsockopt, (HANDLE socket, int level, int name, const void* value, int length)) \
    F(int, ioctlsocket, (HANDLE socket, uint32_t request, uint32_t* value)) \
    F(int, select, (int ignored, ce_fdset* read, ce_fdset* write, ce_fdset* error, const ce_timeval* timeout)) \
    F(int, gethostname, (char* name, int size)) \
    F(struct hostent*, gethostbyname, (const char* name)) \
    F(struct hostent*, gethostbyaddr, (const void* address, int length, int family))

#define MEMBER(result, name, arguments) result (*name) arguments;
static struct { FUNCTIONS(MEMBER) } ws;
#define NAME(result, name, arguments) #name "\0"
static const char names[] = FUNCTIONS(NAME);

int h_errno;

static int toErrno(int code)
{
    static const struct { uint8_t winsock, error; } codes[] =
    {
        {4, EINTR}, {9, EBADF}, {13, EACCES}, {14, EFAULT}, {22, EINVAL}, {24, EMFILE}, {35, EAGAIN}, {36, EINPROGRESS},
        {37, EALREADY}, {38, ENOTSOCK}, {39, EDESTADDRREQ}, {40, EMSGSIZE}, {41, EPROTOTYPE}, {42, ENOPROTOOPT},
        {43, EPROTONOSUPPORT}, {44, EPROTONOSUPPORT}, {45, EOPNOTSUPP}, {46, EPFNOSUPPORT}, {47, EAFNOSUPPORT},
        {48, EADDRINUSE}, {49, EADDRNOTAVAIL}, {50, ENETDOWN}, {51, ENETUNREACH}, {52, ENETRESET}, {53, ECONNABORTED},
        {54, ECONNRESET}, {55, ENOBUFS}, {56, EISCONN}, {57, ENOTCONN}, {58, EPIPE}, {60, ETIMEDOUT}, {61, ECONNREFUSED},
        {64, EHOSTDOWN}, {65, EHOSTUNREACH}, {91, ENETDOWN}, {93, ENETDOWN}, {101, ECONNRESET}
    };
    if (!code)
        return 0;
    for (size_t i = 0; i < sizeof(codes) / sizeof(codes[0]); i++)
    {
        if (codes[i].winsock + 10000 == code)
            return codes[i].error;
    }
    return EIO;
}

static int check(int result)
{
    if (result < 0)
        errno = toErrno(ws.WSAGetLastError());
    return result;
}

// BSD sockets cut off a datagram that is larger than the buffer, which is an error in Winsock.
static ssize_t received(int result, size_t size)
{
    return result < 0 && ws.WSAGetLastError() == WSAEMSGSIZE ? (ssize_t)size : check(result);
}

// Loads Winsock.
static bool start(void)
{
    static volatile int32_t state;
    while (state < 2)
    {
        if (ce_InterlockedCompareExchange(&state, 1, 0) != 0)
        {
            ce_Sleep(1);
            continue;
        }
        bool loaded = false;
        HANDLE module = ce_LoadLibraryW(u"ws2.dll");
        if (module)
        {
            void** function = (void**)&ws;
            loaded = true;
            for (const char* name = names; *name; name++)
            {
                WCHAR wide[24];
                wince_utf16(name, wide, sizeof(wide) / sizeof(wide[0]));
                *function = ce_GetProcAddressW(module, wide);
                loaded = loaded && *function;
                function++;
                while (*name)
                    name++;
            }
            uint32_t data[100]; // WSADATA has 400 bytes.
            loaded = loaded && ws.WSAStartup(0x202, data) == 0;
        }
        ce_InterlockedCompareExchange(&state, loaded ? 2 : 3, 1);
    }
    if (state == 2)
        return true;
    errno = ENETDOWN;
    return false;
}

static int descriptor(HANDLE socket)
{
    if (socket == CE_INVALID_HANDLE)
        return check(-1);
    int fd = wince_new_socket(socket);
    if (fd < 0)
        ws.closesocket(socket);
    return fd;
}

#define SOCKET(fd) \
    HANDLE socket = wince_socket(fd); \
    if (!socket) \
        return -1

// posix.c calls this from close().
int wince_close_socket(HANDLE socket) { return check(ws.closesocket(socket)); }

int socket(int family, int type, int protocol) { return start() ? descriptor(ws.socket(family, type, protocol)) : -1; }
int bind(int fd, const struct sockaddr* address, socklen_t length) { SOCKET(fd); return check(ws.bind(socket, address, length)); }
int listen(int fd, int backlog) { SOCKET(fd); return check(ws.listen(socket, backlog)); }
int accept(int fd, struct sockaddr* address, socklen_t* length) { SOCKET(fd); return descriptor(ws.accept(socket, address, length)); }
int shutdown(int fd, int how) { SOCKET(fd); return check(ws.shutdown(socket, how)); }
ssize_t recv(int fd, void* buffer, size_t size, int flags) { SOCKET(fd); return received(ws.recv(socket, buffer, size, flags), size); }
ssize_t send(int fd, const void* buffer, size_t size, int flags) { SOCKET(fd); return check(ws.send(socket, buffer, size, flags)); }
int getsockname(int fd, struct sockaddr* address, socklen_t* length) { SOCKET(fd); return check(ws.getsockname(socket, address, length)); }
int getpeername(int fd, struct sockaddr* address, socklen_t* length) { SOCKET(fd); return check(ws.getpeername(socket, address, length)); }
int gethostname(char* name, size_t size) { return start() ? check(ws.gethostname(name, size)) : -1; }

ssize_t recvfrom(int fd, void* buffer, size_t size, int flags, struct sockaddr* address, socklen_t* length)
{
    SOCKET(fd);
    return received(ws.recvfrom(socket, buffer, size, flags, address, length), size);
}

ssize_t sendto(int fd, const void* buffer, size_t size, int flags, const struct sockaddr* address, socklen_t length)
{
    SOCKET(fd);
    return check(ws.sendto(socket, buffer, size, flags, address, length));
}

int connect(int fd, const struct sockaddr* address, socklen_t length)
{
    SOCKET(fd);
    int result = ws.connect(socket, address, length);
    if (result < 0)
    {
        int code = ws.WSAGetLastError();
        errno = code == WSAEWOULDBLOCK ? EINPROGRESS : toErrno(code);
    }
    return result;
}

int getsockopt(int fd, int level, int name, void* value, socklen_t* length)
{
    SOCKET(fd);
    int result = check(ws.getsockopt(socket, level, name, value, length));
    if (!result && level == SOL_SOCKET && name == SO_ERROR && *length == sizeof(int))
        *(int*)value = toErrno(*(int*)value);
    return result;
}

int setsockopt(int fd, int level, int name, const void* value, socklen_t length)
{
    SOCKET(fd);
    return check(ws.setsockopt(socket, level, name, value, length));
}

int ioctl(int fd, unsigned long request, ...)
{
    SOCKET(fd);
    va_list arguments;
    va_start(arguments, request);
    uint32_t* value = va_arg(arguments, uint32_t*);
    va_end(arguments);
    return check(ws.ioctlsocket(socket, request, value));
}

static struct hostent* host(struct hostent* result)
{
    if (!result)
    {
        int code = ws.WSAGetLastError() - 11000;
        h_errno = code >= HOST_NOT_FOUND && code <= NO_DATA ? code : NO_RECOVERY;
    }
    return result;
}

struct hostent* gethostbyname(const char* name)
{
    if (start())
        return host(ws.gethostbyname(name));
    h_errno = NO_RECOVERY;
    return NULL;
}

struct hostent* gethostbyaddr(const void* address, socklen_t length, int family)
{
    if (start())
        return host(ws.gethostbyaddr(address, length, family));
    h_errno = NO_RECOVERY;
    return NULL;
}

static bool contains(const ce_fdset* set, HANDLE socket)
{
    for (uint32_t i = 0; i < set->count; i++)
    {
        if (set->sockets[i] == socket)
            return true;
    }
    return false;
}

int poll(struct pollfd* sockets, nfds_t count, int milliseconds)
{
    HANDLE handles[SETSIZE];
    ce_fdset read, write, error;
    read.count = write.count = error.count = 0;
    if (count > SETSIZE)
    {
        errno = EINVAL;
        return -1;
    }
    int result = 0;
    for (nfds_t i = 0; i < count; i++)
    {
        sockets[i].revents = 0;
        handles[i] = wince_socket(sockets[i].fd);
        if (!handles[i])
        {
            sockets[i].revents = POLLNVAL;
            result++;
            continue;
        }
        if (sockets[i].events & POLLIN)
            read.sockets[read.count++] = handles[i];
        // A connection that failed is in the error set only. Elsewhere it is ready for writing too.
        if (sockets[i].events & POLLOUT)
            write.sockets[write.count++] = error.sockets[error.count++] = handles[i];
    }
    if (result)
        return result;
    if (!read.count && !write.count) // select fails without sockets.
    {
        ce_Sleep(milliseconds < 0 ? CE_INFINITE : (uint32_t)milliseconds);
        return 0;
    }
    ce_timeval timeout = {milliseconds / 1000, milliseconds % 1000 * 1000};
    if (check(ws.select(0, &read, &write, &error, milliseconds < 0 ? NULL : &timeout)) < 0)
        return -1;
    for (nfds_t i = 0; i < count; i++)
    {
        if (contains(&read, handles[i]))
            sockets[i].revents |= POLLIN;
        if (contains(&write, handles[i]))
            sockets[i].revents |= POLLOUT;
        if (contains(&error, handles[i]))
            sockets[i].revents |= POLLERR | POLLOUT;
        result += sockets[i].revents != 0;
    }
    return result;
}
