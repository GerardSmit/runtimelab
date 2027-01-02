// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The sockets of the embedded platforms, on the BSD sockets of their SDKs. The app or its host starts the network. Only
// apps with sockets link this file.
//
// It differs from ../pal_networking.c in what these platforms lack: there is no IPv6, no recvmsg and sendmsg, no control
// data, and no epoll or kqueue.

#include <netdb.h>
// The PAL headers use it for the errors of getaddrinfo, which this file does not call.
#define gai_strerror(error) "Unknown error"

#include "pal_networking.h"
#include "pal_networkchange.h"
#include "pal_interfaceaddresses.h"

#include <arpa/inet.h>
#include <errno.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <pthread.h>
#include <stddef.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

// A platform can have a pal_networking_<os>.h, with what its sockets need.
#ifdef PLATFORM_HEADER
#include PLATFORM_HEADER
#else
static bool StartNetwork(void) { return true; }
static int ConvertSocketError(int value) { return value; }
#endif
#ifndef SOCKET_CALLS_MUST_NOT_BLOCK
#define SOCKET_CALLS_MUST_NOT_BLOCK 0
#endif

#ifndef FIONREAD_MAY_DO_NOTHING
#define FIONREAD_MAY_DO_NOTHING 0
#endif

// What the headers of an SDK can lack. The platform does not support it then.
#ifndef SOCK_RAW
#define SOCK_RAW -1
#endif
#ifndef SO_ACCEPTCONN
#define SO_ACCEPTCONN -1
#endif
#ifndef SO_KEEPALIVE
#define SO_KEEPALIVE -1
#endif
#ifndef SO_DONTROUTE
#define SO_DONTROUTE -1
#endif
#ifndef IP_MULTICAST_IF
#define IP_MULTICAST_IF -1
#endif

// One less than the 64 sockets of select on Windows CE, for the socket that wakes the event loop.
#define MAX_SOCKETS 63

// The sockets, and the event loop.
//
// SocketAsyncEngine wants one event each time that a socket becomes ready. poll tells on every call that a socket is
// ready. So the loop stops to watch a socket for what it has reported, and watches it again after a call that would
// block. The managed code always makes such a call before it waits for an event.

typedef struct
{
    int Fd;
    int32_t ReceiveTimeout, SendTimeout; // In milliseconds, 0 for none.
    uintptr_t Data;                      // What the events of this socket carry.
    bool NonBlocking, Registered;
    uint8_t Watched;                     // SocketEvents_SA_READ and SocketEvents_SA_WRITE.
} Socket;

static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
static Socket sockets[MAX_SOCKETS];
static int socketCount;
static bool waiting; // The loop waits, and has not been woken.

static Socket* Find(int fd)
{
    for (int i = 0; i < socketCount; i++)
    {
        if (sockets[i].Fd == fd)
        {
            return &sockets[i];
        }
    }
    return NULL;
}

static Socket* FindOrAdd(int fd)
{
    Socket* socket = Find(fd);
    if (socket == NULL && socketCount < MAX_SOCKETS)
    {
        socket = &sockets[socketCount++];
        *socket = (Socket){.Fd = fd};
    }
    return socket;
}

// The waits for sockets. PollLoop is the one of the event loop, and Wake ends it. It is called with the lock, returns with
// it, and has room for one more socket after the watched ones.

#if SOCKET_CALLS_MUST_NOT_BLOCK

// The longest pause between two looks at the sockets, in milliseconds. The first ones are shorter.
#define MAX_PAUSE 8

static pthread_cond_t wake = PTHREAD_COND_INITIALIZER;

static void Wake(void)
{
    waiting = false;
    pthread_cond_signal(&wake);
}

static int Poll(struct pollfd* polled, nfds_t count, int milliseconds)
{
    for (int pause = 1;; pause = pause < MAX_PAUSE ? pause * 2 : pause)
    {
        int ready = poll(polled, count, 0);
        if (ready != 0 || milliseconds == 0)
        {
            return ready;
        }
        if (milliseconds > 0)
        {
            pause = pause < milliseconds ? pause : milliseconds;
            milliseconds -= pause;
        }
        struct timespec time = {0, pause * 1000000};
        nanosleep(&time, &time); // WUT writes the rest without a check for null.
    }
}

static int PollLoop(struct pollfd* polled, nfds_t watched)
{
    waiting = true;
    for (int pause = 1; waiting; pause = pause < MAX_PAUSE ? pause * 2 : pause)
    {
        if (watched == 0)
        {
            pthread_cond_wait(&wake, &lock);
            continue;
        }
        pthread_mutex_unlock(&lock);
        int ready = poll(polled, watched, 0);
        pthread_mutex_lock(&lock);
        if (ready > 0)
        {
            return ready;
        }
        if (waiting)
        {
            struct timespec time;
            clock_gettime(CLOCK_REALTIME, &time);
            time.tv_nsec += pause * 1000000;
            if (time.tv_nsec >= 1000000000)
            {
                time.tv_sec++;
                time.tv_nsec -= 1000000000;
            }
            pthread_cond_timedwait(&wake, &lock, &time);
        }
        if (ready < 0)
        {
            break; // A socket was closed.
        }
    }
    return 0;
}

#else

static int wakeSocket = -1;

static void Wake(void)
{
    if (waiting && wakeSocket >= 0)
    {
        waiting = false;
        send(wakeSocket, "", 1, 0);
    }
}

// A UDP socket that is connected to itself.
static int CreateWakeSocket(void)
{
    int fd = socket(AF_INET, SOCK_DGRAM, 0);
    struct sockaddr_in address;
    socklen_t length = sizeof(address);
    memset(&address, 0, sizeof(address));
    address.sin_family = AF_INET;
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    if (fd >= 0 &&
        (bind(fd, (struct sockaddr*)&address, sizeof(address)) != 0 ||
         getsockname(fd, (struct sockaddr*)&address, &length) != 0 ||
         connect(fd, (struct sockaddr*)&address, sizeof(address)) != 0))
    {
        close(fd);
        fd = -1;
    }
    return fd;
}

static int Poll(struct pollfd* polled, nfds_t count, int milliseconds) { return poll(polled, count, milliseconds); }

static int PollLoop(struct pollfd* polled, nfds_t watched)
{
    if (wakeSocket < 0)
    {
        wakeSocket = CreateWakeSocket();
    }
    bool canWake = wakeSocket >= 0;
    if (canWake)
    {
        polled[watched] = (struct pollfd){.fd = wakeSocket, .events = POLLIN};
    }
    waiting = true;
    pthread_mutex_unlock(&lock);

    // Without the socket that wakes it, the loop looks for new work all the time.
    int ready = poll(polled, watched + (canWake ? 1 : 0), canWake ? -1 : 10);
    if (ready < 0)
    {
        struct timespec time = {0, 10000000};
        nanosleep(&time, &time); // WUT writes the rest without a check for null.
    }

    pthread_mutex_lock(&lock);
    waiting = false;
    if (canWake && ready > 0 && polled[watched].revents == POLLIN)
    {
        char value;
        recv(wakeSocket, &value, 1, 0);
    }
    else if (canWake && (ready < 0 || polled[watched].revents != 0))
    {
        // The network went away, or a socket was closed.
        close(wakeSocket);
        wakeSocket = -1;
    }
    return ready;
}

#endif

static void Watch(int fd, uint8_t events)
{
    pthread_mutex_lock(&lock);
    Socket* socket = Find(fd);
    if (socket != NULL && socket->Registered && (socket->Watched & events) != events)
    {
        socket->Watched |= events;
        Wake();
    }
    pthread_mutex_unlock(&lock);
}

// SystemNative_Close calls this before it closes a descriptor.
void EmbeddedSocketClosing(int fd);
void EmbeddedSocketClosing(int fd)
{
    pthread_mutex_lock(&lock);
    Socket* socket = Find(fd);
    if (socket != NULL)
    {
        *socket = sockets[--socketCount];
        Wake();
    }
    pthread_mutex_unlock(&lock);
}

int32_t SystemNative_CreateSocketEventPort(intptr_t* port)
{
    *port = 0; // There is one.
    return Error_SUCCESS;
}

int32_t SystemNative_CloseSocketEventPort(intptr_t port)
{
    (void)port;
    return Error_SUCCESS;
}

int32_t SystemNative_CreateSocketEventBuffer(int32_t count, SocketEvent** buffer)
{
    (void)count; // The caller asks for 1024.
    *buffer = (SocketEvent*)calloc(MAX_SOCKETS, sizeof(SocketEvent));
    return *buffer == NULL ? Error_ENOMEM : Error_SUCCESS;
}

int32_t SystemNative_FreeSocketEventBuffer(SocketEvent* buffer)
{
    free(buffer);
    return Error_SUCCESS;
}

int32_t SystemNative_TryChangeSocketEventRegistration(
    intptr_t port, intptr_t socket, int32_t currentEvents, int32_t newEvents, uintptr_t data)
{
    (void)port;
    (void)currentEvents;
    pthread_mutex_lock(&lock);
    Socket* entry = FindOrAdd((int)socket);
    if (entry != NULL)
    {
        entry->Registered = newEvents != 0;
        entry->Watched = newEvents & (SocketEvents_SA_READ | SocketEvents_SA_WRITE);
        entry->Data = data;
        Wake();
    }
    pthread_mutex_unlock(&lock);
    return entry == NULL ? Error_ENOSPC : Error_SUCCESS;
}

int32_t SystemNative_WaitForSocketEvents(intptr_t port, SocketEvent* buffer, int32_t* count)
{
    (void)port;
    int32_t capacity = *count;
    int32_t found = 0;
    while (found == 0)
    {
        struct pollfd polled[MAX_SOCKETS + 1];
        uintptr_t data[MAX_SOCKETS];
        nfds_t watched = 0;

        pthread_mutex_lock(&lock);
        for (int i = 0; i < socketCount; i++)
        {
            Socket* socket = &sockets[i];
            if (socket->Registered && socket->Watched != 0)
            {
                data[watched] = socket->Data;
                polled[watched++] = (struct pollfd){.fd = socket->Fd,
                    .events = (short)(((socket->Watched & SocketEvents_SA_READ) ? POLLIN : 0) |
                                      ((socket->Watched & SocketEvents_SA_WRITE) ? POLLOUT : 0))};
            }
        }
        int ready = PollLoop(polled, watched);
        for (nfds_t i = 0; ready > 0 && i < watched && found < capacity; i++)
        {
            Socket* socket = Find(polled[i].fd);
            if (polled[i].revents == 0 || socket == NULL || !socket->Registered || socket->Data != data[i])
            {
                continue;
            }
            int32_t events = (polled[i].revents & ~(POLLIN | POLLOUT)) != 0
                ? SocketEvents_SA_READ | SocketEvents_SA_WRITE
                : ((polled[i].revents & POLLIN) ? SocketEvents_SA_READ : 0) |
                  ((polled[i].revents & POLLOUT) ? SocketEvents_SA_WRITE : 0);
            socket->Watched &= (uint8_t)~events;
            buffer[found++] = (SocketEvent){.Data = data[i], .Events = events};
        }
        pthread_mutex_unlock(&lock);
    }
    *count = found;
    return Error_SUCCESS;
}

static int32_t LastError(void)
{
    return SystemNative_ConvertErrorPlatformToPal(errno);
}

static int32_t ErrorOf(int result)
{
    return result < 0 ? LastError() : Error_SUCCESS;
}

// The error of a call that waits for events of the socket when it would block.
static int32_t BlockedError(int fd, uint8_t events)
{
    int code = errno;
    if (code == EAGAIN || code == EWOULDBLOCK || code == EINPROGRESS)
    {
        Watch(fd, events);
    }
    return SystemNative_ConvertErrorPlatformToPal(code);
}

// Waits for a socket with a timeout before a call that blocks, because not every SDK has SO_RCVTIMEO and SO_SNDTIMEO.
static bool WaitTimeout(int fd, uint8_t event)
{
    pthread_mutex_lock(&lock);
    Socket* socket = Find(fd);
    bool nonBlocking = socket != NULL && socket->NonBlocking;
    int32_t timeout = socket == NULL || nonBlocking ? 0
        : event == SocketEvents_SA_READ ? socket->ReceiveTimeout : socket->SendTimeout;
    pthread_mutex_unlock(&lock);
    if (timeout <= 0)
    {
        if (!SOCKET_CALLS_MUST_NOT_BLOCK || socket == NULL || nonBlocking)
        {
            return true;
        }
        timeout = -1;
    }
    struct pollfd polled = {.fd = fd, .events = event == SocketEvents_SA_READ ? POLLIN : POLLOUT};
    int ready = Poll(&polled, 1, timeout);
    if (ready == 0)
    {
        errno = EAGAIN;
    }
    return ready > 0;
}

#if SOCKET_CALLS_MUST_NOT_BLOCK
static bool IsBlocking(int fd)
{
    pthread_mutex_lock(&lock);
    Socket* socket = Find(fd);
    bool blocking = socket != NULL && !socket->NonBlocking;
    pthread_mutex_unlock(&lock);
    return blocking;
}
#else
#define IsBlocking(fd) false
#endif

static int32_t SetTimeout(intptr_t fd, int32_t milliseconds, uint8_t event)
{
    pthread_mutex_lock(&lock);
    Socket* socket = FindOrAdd((int)fd);
    if (socket != NULL)
    {
        *(event == SocketEvents_SA_READ ? &socket->ReceiveTimeout : &socket->SendTimeout) = milliseconds;
    }
    pthread_mutex_unlock(&lock);
    return socket == NULL ? Error_ENOBUFS : Error_SUCCESS;
}

int32_t SystemNative_SetReceiveTimeout(intptr_t socket, int32_t millisecondsTimeout)
{
    return SetTimeout(socket, millisecondsTimeout, SocketEvents_SA_READ);
}

int32_t SystemNative_SetSendTimeout(intptr_t socket, int32_t millisecondsTimeout)
{
    return SetTimeout(socket, millisecondsTimeout, SocketEvents_SA_WRITE);
}

static bool SetBlocking(int fd, bool blocking)
{
    int value = !blocking;
    return ioctl(fd, FIONBIO, &value) >= 0;
}

int32_t SystemNative_FcntlSetIsNonBlocking(intptr_t fd, int32_t isNonBlocking)
{
    if (!SOCKET_CALLS_MUST_NOT_BLOCK && !SetBlocking((int)fd, isNonBlocking == 0))
    {
        return -1;
    }
    pthread_mutex_lock(&lock);
    Socket* socket = FindOrAdd((int)fd);
    if (socket != NULL)
    {
        socket->NonBlocking = isNonBlocking != 0;
    }
    pthread_mutex_unlock(&lock);
    return 0;
}

// FD_CLOEXEC: there are no other processes that share a socket.
int32_t SystemNative_FcntlGetFD(intptr_t fd)
{
    (void)fd;
    return 1;
}

// The poll of sockets, which SystemNative_Poll calls. Everything else is always ready.
int32_t EmbeddedSocketPoll(PollEvent* pollEvents, uint32_t eventCount, int32_t milliseconds, uint32_t* triggered);
int32_t EmbeddedSocketPoll(PollEvent* pollEvents, uint32_t eventCount, int32_t milliseconds, uint32_t* triggered)
{
    static const struct { int16_t Pal; short Platform; } map[] =
    {
        {PAL_POLLIN, POLLIN}, {PAL_POLLPRI, POLLPRI}, {PAL_POLLOUT, POLLOUT},
        {PAL_POLLERR, POLLERR}, {PAL_POLLHUP, POLLHUP}, {PAL_POLLNVAL, POLLNVAL}
    };
    if (pollEvents == NULL || triggered == NULL)
    {
        return Error_EFAULT;
    }
    if (eventCount > MAX_SOCKETS)
    {
        return Error_EINVAL;
    }
    struct pollfd polled[MAX_SOCKETS];
    uint8_t positions[MAX_SOCKETS];
    nfds_t count = 0;
    *triggered = 0;
    for (uint32_t i = 0; i < eventCount; i++)
    {
        int value;
        socklen_t length = sizeof(value);
        pollEvents[i].TriggeredEvents = 0;
        if (getsockopt(pollEvents[i].FileDescriptor, SOL_SOCKET, SO_TYPE, &value, &length) != 0 && errno == ENOTSOCK)
        {
            pollEvents[i].TriggeredEvents = pollEvents[i].Events;
            (*triggered)++;
            continue;
        }
        positions[count] = (uint8_t)i;
        polled[count] = (struct pollfd){.fd = pollEvents[i].FileDescriptor};
        for (size_t n = 0; n < sizeof(map) / sizeof(map[0]); n++)
        {
            if (pollEvents[i].Events & map[n].Pal)
            {
                polled[count].events |= map[n].Platform;
            }
        }
        count++;
    }
    if (count == 0)
    {
        return Error_SUCCESS;
    }
    if (Poll(polled, count, *triggered != 0 ? 0 : milliseconds) < 0)
    {
        return LastError();
    }
    for (nfds_t i = 0; i < count; i++)
    {
        PollEvent* event = &pollEvents[positions[i]];
        for (size_t n = 0; n < sizeof(map) / sizeof(map[0]); n++)
        {
            if (polled[i].revents & map[n].Platform)
            {
                event->TriggeredEvents |= map[n].Pal;
            }
        }
        *triggered += event->TriggeredEvents != 0;
        // A connection that is not ready yet: the caller waits for the event of it.
        if (event->TriggeredEvents == 0 && (event->Events & PAL_POLLOUT))
        {
            Watch(polled[i].fd, SocketEvents_SA_WRITE);
        }
    }
    return Error_SUCCESS;
}

int32_t SystemNative_Select(int* readFds, int readFdsCount, int* writeFds, int writeFdsCount, int* errorFds,
    int errorFdsCount, int32_t microseconds, int32_t maxFd, int* triggered)
{
    (void)maxFd;
    int* sets[] = {readFds, writeFds, errorFds};
    int counts[] = {readFdsCount, writeFdsCount, errorFdsCount};
    static const int16_t events[] = {PAL_POLLIN, PAL_POLLOUT, PAL_POLLPRI};
    PollEvent polled[MAX_SOCKETS];
    uint32_t count = 0;
    for (int set = 0; set < 3; set++)
    {
        for (int i = 0; i < counts[set]; i++)
        {
            if (count == MAX_SOCKETS)
            {
                return Error_EINVAL;
            }
            polled[count++] = (PollEvent){.FileDescriptor = sets[set][i], .Events = events[set]};
        }
    }
    uint32_t ready;
    int32_t error = EmbeddedSocketPoll(polled, count, microseconds < 0 ? -1 : (microseconds + 999) / 1000, &ready);
    if (error != Error_SUCCESS)
    {
        return error;
    }
    *triggered = (int)ready;
    count = 0;
    for (int set = 0; set < 3; set++)
    {
        int16_t accepted = set == 0 ? PAL_POLLIN | PAL_POLLHUP | PAL_POLLERR : set == 1 ? PAL_POLLOUT : PAL_POLLPRI | PAL_POLLERR;
        for (int i = 0; i < counts[set]; i++)
        {
            sets[set][i] = (polled[count++].TriggeredEvents & accepted) != 0;
        }
    }
    return Error_SUCCESS;
}

// Addresses.

// The layout of an IPv6 address, for the addresses that the managed code builds. No socket takes it.
typedef struct
{
    uint16_t Family, Port;
    uint32_t FlowInfo;
    uint8_t Address[NUM_BYTES_IN_IPV6_ADDRESS];
    uint32_t ScopeId;
} Address6;
#define FAMILY_INET6 23

static bool HasFamily(const uint8_t* address, int32_t length, sa_family_t* family)
{
    if (address == NULL || length < (int32_t)(offsetof(struct sockaddr, sa_family) + sizeof(*family)))
    {
        return false;
    }
    memcpy(family, address + offsetof(struct sockaddr, sa_family), sizeof(*family));
    return true;
}

static bool HasFamilyAndSize(const uint8_t* address, int32_t length, sa_family_t expected, size_t size, int32_t* error)
{
    sa_family_t family;
    bool valid = HasFamily(address, length, &family);
    *error = !valid || (family == expected && length < (int32_t)size) ? Error_EFAULT
        : family != expected ? Error_EINVAL : Error_SUCCESS;
    return *error == Error_SUCCESS;
}

int32_t SystemNative_GetSocketAddressSizes(
    int32_t* ipv4SocketAddressSize, int32_t* ipv6SocketAddressSize, int32_t* udsSocketAddressSize, int32_t* maxSocketAddressSize)
{
    *ipv4SocketAddressSize = sizeof(struct sockaddr_in);
    *ipv6SocketAddressSize = sizeof(Address6);
    SystemNative_GetDomainSocketSizes(&(int32_t){0}, &(int32_t){0}, udsSocketAddressSize);
    *maxSocketAddressSize = SystemNative_GetMaximumAddressSize();
    return Error_SUCCESS;
}

int32_t SystemNative_GetMaximumAddressSize(void) { return 128; }

// The sizes of Linux. There are no such sockets.
void SystemNative_GetDomainSocketSizes(int32_t* pathOffset, int32_t* pathSize, int32_t* addressSize)
{
    *pathOffset = 2;
    *pathSize = 108;
    *addressSize = 110;
}

int32_t SystemNative_GetAddressFamily(const uint8_t* socketAddress, int32_t socketAddressLen, int32_t* addressFamily)
{
    sa_family_t family;
    if (!HasFamily(socketAddress, socketAddressLen, &family))
    {
        return Error_EFAULT;
    }
    *addressFamily = family == AF_INET ? AddressFamily_AF_INET : family == FAMILY_INET6 ? AddressFamily_AF_INET6
        : family == AF_UNSPEC ? AddressFamily_AF_UNSPEC : AddressFamily_AF_UNKNOWN;
    return Error_SUCCESS;
}

int32_t SystemNative_SetAddressFamily(uint8_t* socketAddress, int32_t socketAddressLen, int32_t addressFamily)
{
    sa_family_t family;
    if (!HasFamily(socketAddress, socketAddressLen, &family))
    {
        return Error_EFAULT;
    }
    if (addressFamily != AddressFamily_AF_INET && addressFamily != AddressFamily_AF_INET6 && addressFamily != AddressFamily_AF_UNSPEC)
    {
        return Error_EAFNOSUPPORT;
    }
    family = addressFamily == AddressFamily_AF_INET ? AF_INET : addressFamily == AddressFamily_AF_INET6 ? FAMILY_INET6 : AF_UNSPEC;
    memcpy(socketAddress + offsetof(struct sockaddr, sa_family), &family, sizeof(family));
    return Error_SUCCESS;
}

_Static_assert(offsetof(struct sockaddr_in, sin_port) == offsetof(Address6, Port), "both families have the port in one place");

int32_t SystemNative_GetPort(const uint8_t* socketAddress, int32_t socketAddressLen, uint16_t* port)
{
    int32_t error;
    if (!HasFamilyAndSize(socketAddress, socketAddressLen, AF_INET, sizeof(struct sockaddr_in), &error) &&
        !HasFamilyAndSize(socketAddress, socketAddressLen, FAMILY_INET6, sizeof(Address6), &error))
    {
        return error == Error_EINVAL ? Error_EAFNOSUPPORT : error;
    }
    uint16_t value;
    memcpy(&value, socketAddress + offsetof(Address6, Port), sizeof(value));
    *port = ntohs(value);
    return Error_SUCCESS;
}

int32_t SystemNative_SetPort(uint8_t* socketAddress, int32_t socketAddressLen, uint16_t port)
{
    uint16_t ignored;
    int32_t error = SystemNative_GetPort(socketAddress, socketAddressLen, &ignored);
    if (error == Error_SUCCESS)
    {
        port = htons(port);
        memcpy(socketAddress + offsetof(Address6, Port), &port, sizeof(port));
    }
    return error;
}

int32_t SystemNative_GetIPv4Address(const uint8_t* socketAddress, int32_t socketAddressLen, uint32_t* address)
{
    int32_t error;
    if (HasFamilyAndSize(socketAddress, socketAddressLen, AF_INET, sizeof(struct sockaddr_in), &error))
    {
        memcpy(address, socketAddress + offsetof(struct sockaddr_in, sin_addr), sizeof(*address));
    }
    return error;
}

int32_t SystemNative_SetIPv4Address(uint8_t* socketAddress, int32_t socketAddressLen, uint32_t address)
{
    int32_t error;
    if (HasFamilyAndSize(socketAddress, socketAddressLen, AF_INET, sizeof(struct sockaddr_in), &error))
    {
        memcpy(socketAddress + offsetof(struct sockaddr_in, sin_addr), &address, sizeof(address));
    }
    return error;
}

int32_t SystemNative_GetIPv6Address(
    const uint8_t* socketAddress, int32_t socketAddressLen, uint8_t* address, int32_t addressLen, uint32_t* scopeId)
{
    int32_t error;
    if (HasFamilyAndSize(socketAddress, socketAddressLen, FAMILY_INET6, sizeof(Address6), &error) &&
        addressLen >= NUM_BYTES_IN_IPV6_ADDRESS)
    {
        memcpy(address, socketAddress + offsetof(Address6, Address), NUM_BYTES_IN_IPV6_ADDRESS);
        memcpy(scopeId, socketAddress + offsetof(Address6, ScopeId), sizeof(*scopeId));
    }
    return error;
}

int32_t SystemNative_SetIPv6Address(
    uint8_t* socketAddress, int32_t socketAddressLen, uint8_t* address, int32_t addressLen, uint32_t scopeId)
{
    int32_t error;
    if (HasFamilyAndSize(socketAddress, socketAddressLen, FAMILY_INET6, sizeof(Address6), &error) &&
        addressLen >= NUM_BYTES_IN_IPV6_ADDRESS)
    {
        memset(socketAddress + offsetof(Address6, FlowInfo), 0, sizeof(uint32_t));
        memcpy(socketAddress + offsetof(Address6, Address), address, NUM_BYTES_IN_IPV6_ADDRESS);
        memcpy(socketAddress + offsetof(Address6, ScopeId), &scopeId, sizeof(scopeId));
    }
    return error;
}

// Names.

static int32_t ConvertHostError(int code)
{
    switch (code)
    {
        case TRY_AGAIN: return GetAddrInfoErrorFlags_EAI_AGAIN;
        case NO_RECOVERY: return GetAddrInfoErrorFlags_EAI_FAIL;
        default: return GetAddrInfoErrorFlags_EAI_NONAME;
    }
}

static int32_t SetHostEntry(HostEntry* entry, const char* name, char** addresses)
{
    int32_t count = 0;
    while (addresses[count] != NULL)
    {
        count++;
    }
    entry->CanonicalName = (uint8_t*)strdup(name);
    entry->IPAddressList = (IPAddress*)calloc((size_t)count + 1, sizeof(IPAddress));
    if (entry->CanonicalName == NULL || entry->IPAddressList == NULL)
    {
        SystemNative_FreeHostEntry(entry);
        return GetAddrInfoErrorFlags_EAI_MEMORY;
    }
    for (int32_t i = 0; i < count; i++)
    {
        memcpy(entry->IPAddressList[i].Address, addresses[i], NUM_BYTES_IN_IPV4_ADDRESS);
    }
    entry->IPAddressCount = count;
    return GetAddrInfoErrorFlags_EAI_SUCCESS;
}

static bool NetworkStarted(void)
{
    static pthread_mutex_t startLock = PTHREAD_MUTEX_INITIALIZER;
    pthread_mutex_lock(&startLock);
    bool started = StartNetwork();
    pthread_mutex_unlock(&startLock);
    return started;
}

// gethostbyname can return the same memory to every thread.
static pthread_mutex_t hostLock = PTHREAD_MUTEX_INITIALIZER;

int32_t SystemNative_GetHostEntryForName(const uint8_t* address, int32_t addressFamily, HostEntry* entry)
{
    if (address == NULL || entry == NULL)
    {
        return GetAddrInfoErrorFlags_EAI_BADARG;
    }
    memset(entry, 0, sizeof(*entry));
    if (addressFamily != AddressFamily_AF_INET && addressFamily != AddressFamily_AF_UNSPEC)
    {
        return addressFamily == AddressFamily_AF_INET6 ? GetAddrInfoErrorFlags_EAI_NONAME : GetAddrInfoErrorFlags_EAI_FAMILY;
    }
    if (strcasecmp((const char*)address, "localhost") == 0)
    {
        // Without a network, the SDK may not know it.
        char loopback[] = {127, 0, 0, 1};
        char* addresses[] = {loopback, NULL};
        return SetHostEntry(entry, (const char*)address, addresses);
    }
    if (!NetworkStarted())
    {
        return GetAddrInfoErrorFlags_EAI_FAIL;
    }
    pthread_mutex_lock(&hostLock);
    struct hostent* host = gethostbyname((const char*)address);
    int32_t result = host == NULL ? ConvertHostError(h_errno)
        : SetHostEntry(entry, host->h_name != NULL ? host->h_name : (const char*)address, host->h_addr_list);
    pthread_mutex_unlock(&hostLock);
    return result;
}

void SystemNative_FreeHostEntry(HostEntry* entry)
{
    if (entry != NULL)
    {
        free(entry->CanonicalName);
        free(entry->IPAddressList);
        memset(entry, 0, sizeof(*entry));
    }
}

// The name of an address, for Dns.GetHostEntry. The caller asks for no service.
int32_t SystemNative_GetNameInfo(const uint8_t* address, int32_t addressLength, int8_t isIPv6, uint8_t* host,
    int32_t hostLength, uint8_t* service, int32_t serviceLength, int32_t flags)
{
    (void)flags;
    if (isIPv6 || addressLength != NUM_BYTES_IN_IPV4_ADDRESS)
    {
        return GetAddrInfoErrorFlags_EAI_FAMILY;
    }
    if (!NetworkStarted())
    {
        return GetAddrInfoErrorFlags_EAI_FAIL;
    }
    if (service != NULL && serviceLength > 0)
    {
        service[0] = 0;
    }
    pthread_mutex_lock(&hostLock);
    struct hostent* found = gethostbyaddr(address, NUM_BYTES_IN_IPV4_ADDRESS, AF_INET);
    int32_t result = found == NULL ? ConvertHostError(h_errno) : found->h_name == NULL ? GetAddrInfoErrorFlags_EAI_NONAME
        : strlen(found->h_name) >= (size_t)hostLength ? GetAddrInfoErrorFlags_EAI_MEMORY : GetAddrInfoErrorFlags_EAI_SUCCESS;
    if (result == GetAddrInfoErrorFlags_EAI_SUCCESS)
    {
        strcpy((char*)host, found->h_name);
    }
    pthread_mutex_unlock(&hostLock);
    return result;
}

int32_t SystemNative_GetHostName(uint8_t* name, int32_t nameLength)
{
    if (!NetworkStarted())
    {
        errno = ENETDOWN;
        return -1;
    }
    return gethostname((char*)name, (size_t)nameLength);
}

int32_t SystemNative_GetDomainName(uint8_t* name, int32_t nameLength)
{
    (void)name;
    (void)nameLength;
    errno = ENOTSUP;
    return -1;
}

// Sockets.

static int32_t AddSocket(int fd, intptr_t* result)
{
    pthread_mutex_lock(&lock);
    bool added = FindOrAdd(fd) != NULL;
    pthread_mutex_unlock(&lock);
    if (!added)
    {
        close(fd);
        return Error_EMFILE;
    }
    *result = fd;
    return Error_SUCCESS;
}

int32_t SystemNative_Socket(int32_t addressFamily, int32_t socketType, int32_t protocolType, intptr_t* createdSocket)
{
    *createdSocket = -1;
    if (addressFamily != AddressFamily_AF_INET)
    {
        return Error_EAFNOSUPPORT;
    }
    int type = socketType == SocketType_SOCK_STREAM ? SOCK_STREAM : socketType == SocketType_SOCK_DGRAM ? SOCK_DGRAM
        : socketType == SocketType_SOCK_RAW ? SOCK_RAW : -1;
    if (type < 0)
    {
        return Error_EPROTOTYPE;
    }
    if (!NetworkStarted())
    {
        return Error_ENETDOWN;
    }
    int fd = socket(AF_INET, type, protocolType); // The protocols have the numbers of the internet.
    if (fd < 0)
    {
        return LastError();
    }
    if (SOCKET_CALLS_MUST_NOT_BLOCK)
    {
        SetBlocking(fd, false);
    }
    return AddSocket(fd, createdSocket);
}

int32_t SystemNative_Accept(intptr_t socket, uint8_t* socketAddress, int32_t* socketAddressLen, intptr_t* acceptedSocket)
{
    *acceptedSocket = -1;
    if (!WaitTimeout((int)socket, SocketEvents_SA_READ))
    {
        return BlockedError((int)socket, SocketEvents_SA_READ);
    }
    struct sockaddr_in address;
    socklen_t length = sizeof(address);
    int fd = accept((int)socket, (struct sockaddr*)&address, &length);
    if (fd < 0)
    {
        *socketAddressLen = 0;
        return BlockedError((int)socket, SocketEvents_SA_READ);
    }
    // The new socket can have the mode of the one that listens, and the caller expects one that blocks.
    SetBlocking(fd, !SOCKET_CALLS_MUST_NOT_BLOCK);
    *socketAddressLen = *socketAddressLen < (int32_t)length ? *socketAddressLen : (int32_t)length;
    memcpy(socketAddress, &address, (size_t)*socketAddressLen);
    return AddSocket(fd, acceptedSocket);
}

// A copy of an address, which is aligned.
static bool CopyAddress(const uint8_t* socketAddress, int32_t length, struct sockaddr_in* address, int32_t* error)
{
    bool valid = HasFamilyAndSize(socketAddress, length, AF_INET, sizeof(*address), error);
    if (valid)
    {
        memcpy(address, socketAddress, sizeof(*address));
    }
    else if (*error == Error_EINVAL)
    {
        *error = Error_EAFNOSUPPORT;
    }
    return valid;
}

int32_t SystemNative_Bind(intptr_t socket, int32_t protocolType, uint8_t* socketAddress, int32_t socketAddressLen)
{
    (void)protocolType;
    struct sockaddr_in address;
    int32_t error;
    return CopyAddress(socketAddress, socketAddressLen, &address, &error)
        ? ErrorOf(bind((int)socket, (struct sockaddr*)&address, sizeof(address))) : error;
}

int32_t SystemNative_Connect(intptr_t socket, uint8_t* socketAddress, int32_t socketAddressLen)
{
    struct sockaddr_in address;
    int32_t error;
    if (!CopyAddress(socketAddress, socketAddressLen, &address, &error))
    {
        return error;
    }
    if (connect((int)socket, (struct sockaddr*)&address, sizeof(address)) == 0)
    {
        return Error_SUCCESS;
    }
    if (SOCKET_CALLS_MUST_NOT_BLOCK && errno == EINPROGRESS && IsBlocking((int)socket))
    {
        struct pollfd polled = {.fd = (int)socket, .events = POLLOUT};
        return Poll(&polled, 1, -1) < 0 || SystemNative_GetSocketErrorOption(socket, &error) != Error_SUCCESS ? LastError() : error;
    }
    return BlockedError((int)socket, SocketEvents_SA_WRITE);
}

int32_t SystemNative_Connectx(intptr_t socket, uint8_t* socketAddress, int32_t socketAddressLen, uint8_t* data,
    int32_t dataLen, int32_t tfo, int* sent)
{
    (void)tfo;
    *sent = 0;
    int32_t error = SystemNative_Connect(socket, socketAddress, socketAddressLen);
    return error == Error_SUCCESS && dataLen > 0 ? SystemNative_Send(socket, data, dataLen, 0, (int32_t*)sent) : error;
}

int32_t SystemNative_Listen(intptr_t socket, int32_t backlog) { return ErrorOf(listen((int)socket, backlog)); }

int32_t SystemNative_Shutdown(intptr_t socket, int32_t socketShutdown)
{
    int how = socketShutdown == SocketShutdown_SHUT_READ ? SHUT_RD : socketShutdown == SocketShutdown_SHUT_WRITE ? SHUT_WR : SHUT_RDWR;
    return ErrorOf(shutdown((int)socket, how));
}

int32_t SystemNative_Disconnect(intptr_t socket) { return ErrorOf(shutdown((int)socket, SHUT_RDWR)); }

static int32_t GetName(int result, const struct sockaddr_in* address, socklen_t length, uint8_t* socketAddress, int32_t* socketAddressLen)
{
    if (result < 0)
    {
        *socketAddressLen = 0;
        return LastError();
    }
    *socketAddressLen = *socketAddressLen < (int32_t)length ? *socketAddressLen : (int32_t)length;
    memcpy(socketAddress, address, (size_t)*socketAddressLen);
    return Error_SUCCESS;
}

int32_t SystemNative_GetPeerName(intptr_t socket, uint8_t* socketAddress, int32_t* socketAddressLen)
{
    struct sockaddr_in address;
    socklen_t length = sizeof(address);
    int result = getpeername((int)socket, (struct sockaddr*)&address, &length);
    return GetName(result, &address, length, socketAddress, socketAddressLen);
}

int32_t SystemNative_GetSockName(intptr_t socket, uint8_t* socketAddress, int32_t* socketAddressLen)
{
    struct sockaddr_in address;
    socklen_t length = sizeof(address);
    int result = getsockname((int)socket, (struct sockaddr*)&address, &length);
    return GetName(result, &address, length, socketAddress, socketAddressLen);
}

// The platform has no flag for a file without a reader (MSG_NOSIGNAL), and no SIGPIPE either.
static bool ConvertFlags(int32_t flags, int* result)
{
    *result = ((flags & SocketFlags_MSG_OOB) ? MSG_OOB : 0) | ((flags & SocketFlags_MSG_PEEK) ? MSG_PEEK : 0) |
              ((flags & SocketFlags_MSG_DONTROUTE) ? MSG_DONTROUTE : 0);
    return (flags & ~(SocketFlags_MSG_OOB | SocketFlags_MSG_PEEK | SocketFlags_MSG_DONTROUTE)) == 0;
}

static ssize_t ReceiveFrom(int fd, void* buffer, size_t size, int flags, struct sockaddr_in* address, socklen_t* length)
{
    if (!WaitTimeout(fd, SocketEvents_SA_READ))
    {
        return -1;
    }
    ssize_t result;
    do
    {
        result = address == NULL ? recv(fd, buffer, size, flags)
                                 : recvfrom(fd, buffer, size, flags, (struct sockaddr*)address, length);
    }
    while (result < 0 && (errno == EINTR || (SOCKET_CALLS_MUST_NOT_BLOCK && errno == EAGAIN && IsBlocking(fd) && WaitTimeout(fd, SocketEvents_SA_READ))));
    return result;
}

static ssize_t SendTo(int fd, const void* buffer, size_t size, int flags, const struct sockaddr_in* address)
{
    if (!WaitTimeout(fd, SocketEvents_SA_WRITE))
    {
        return -1;
    }
    ssize_t result;
    do
    {
        result = address == NULL ? send(fd, buffer, size, flags)
                                 : sendto(fd, buffer, size, flags, (const struct sockaddr*)address, sizeof(*address));
    }
    while (result < 0 && (errno == EINTR || (SOCKET_CALLS_MUST_NOT_BLOCK && errno == EAGAIN && IsBlocking(fd) && WaitTimeout(fd, SocketEvents_SA_WRITE))));
    return result;
}

int32_t SystemNative_Receive(intptr_t socket, void* buffer, int32_t bufferLen, int32_t flags, int32_t* received)
{
    *received = 0;
    int platformFlags;
    if (!ConvertFlags(flags, &platformFlags))
    {
        return Error_ENOTSUP;
    }
    ssize_t result = ReceiveFrom((int)socket, buffer, (size_t)bufferLen, platformFlags, NULL, NULL);
    if (result < 0)
    {
        return BlockedError((int)socket, SocketEvents_SA_READ);
    }
    *received = (int32_t)result;
    return Error_SUCCESS;
}

int32_t SystemNative_Send(intptr_t socket, void* buffer, int32_t bufferLen, int32_t flags, int32_t* sent)
{
    *sent = 0;
    int platformFlags;
    if (!ConvertFlags(flags, &platformFlags))
    {
        return Error_ENOTSUP;
    }
    ssize_t result = SendTo((int)socket, buffer, (size_t)bufferLen, platformFlags, NULL);
    if (result < 0)
    {
        return BlockedError((int)socket, SocketEvents_SA_WRITE);
    }
    *sent = (int32_t)result;
    return Error_SUCCESS;
}

// One buffer for a message in more than one part. The result is the buffer of the part when there is only one.
static uint8_t* JoinVectors(const MessageHeader* header, size_t* size, bool* allocated)
{
    *size = 0;
    for (int32_t i = 0; i < header->IOVectorCount; i++)
    {
        *size += header->IOVectors[i].Count;
    }
    *allocated = header->IOVectorCount != 1;
    return *allocated ? (uint8_t*)malloc(*size + 1) : header->IOVectors[0].Base;
}

static void CopyVectors(const MessageHeader* header, uint8_t* joined, size_t size, bool fromJoined)
{
    for (int32_t i = 0; i < header->IOVectorCount && size > 0; i++)
    {
        size_t count = header->IOVectors[i].Count < size ? header->IOVectors[i].Count : size;
        if (fromJoined)
        {
            memcpy(header->IOVectors[i].Base, joined, count);
        }
        else
        {
            memcpy(joined, header->IOVectors[i].Base, count);
        }
        joined += count;
        size -= count;
    }
}

int32_t SystemNative_ReceiveMessage(intptr_t socket, MessageHeader* messageHeader, int32_t flags, int64_t* received)
{
    *received = 0;
    int platformFlags;
    if (!ConvertFlags(flags, &platformFlags))
    {
        return Error_ENOTSUP;
    }
    size_t size;
    bool allocated;
    uint8_t* buffer = JoinVectors(messageHeader, &size, &allocated);
    if (allocated && buffer == NULL)
    {
        return Error_ENOMEM;
    }
    struct sockaddr_in address;
    socklen_t length = sizeof(address);
    memset(&address, 0, sizeof(address));
    bool hasAddress = messageHeader->SocketAddressLen > 0;
    ssize_t result = ReceiveFrom((int)socket, buffer, size, platformFlags, hasAddress ? &address : NULL, &length);
    int32_t error = result < 0 ? BlockedError((int)socket, SocketEvents_SA_READ) : Error_SUCCESS;
    if (error == Error_SUCCESS)
    {
        *received = result;
        if (allocated)
        {
            CopyVectors(messageHeader, buffer, (size_t)result, true);
        }
        // A stream gives no address.
        length = hasAddress && address.sin_family == AF_INET ? sizeof(address) : 0;
        if ((int32_t)length > messageHeader->SocketAddressLen)
        {
            length = (socklen_t)messageHeader->SocketAddressLen;
        }
        memcpy(messageHeader->SocketAddress, &address, length);
        messageHeader->SocketAddressLen = (int32_t)length;
        messageHeader->ControlBufferLen = 0;
        messageHeader->Flags = 0;
    }
    if (allocated)
    {
        free(buffer);
    }
    return error;
}

int32_t SystemNative_SendMessage(intptr_t socket, MessageHeader* messageHeader, int32_t flags, int64_t* sent)
{
    *sent = 0;
    int platformFlags;
    struct sockaddr_in address;
    int32_t error = Error_SUCCESS;
    bool hasAddress = messageHeader->SocketAddressLen > 0;
    if (!ConvertFlags(flags, &platformFlags))
    {
        return Error_ENOTSUP;
    }
    if (hasAddress && !CopyAddress(messageHeader->SocketAddress, messageHeader->SocketAddressLen, &address, &error))
    {
        return error;
    }
    size_t size;
    bool allocated;
    uint8_t* buffer = JoinVectors(messageHeader, &size, &allocated);
    if (allocated)
    {
        if (buffer == NULL)
        {
            return Error_ENOMEM;
        }
        CopyVectors(messageHeader, buffer, size, false);
    }
    ssize_t result = SendTo((int)socket, buffer, size, platformFlags, hasAddress ? &address : NULL);
    error = result < 0 ? BlockedError((int)socket, SocketEvents_SA_WRITE) : Error_SUCCESS;
    *sent = result < 0 ? 0 : result;
    if (allocated)
    {
        free(buffer);
    }
    return error;
}

int32_t SystemNative_ReceiveSocketError(intptr_t socket, MessageHeader* messageHeader)
{
    (void)socket;
    (void)messageHeader;
    return Error_ENOTSUP;
}

int32_t SystemNative_SendFile(intptr_t out_fd, intptr_t in_fd, int64_t offset, int64_t count, int64_t* sent)
{
    *sent = 0;
    char buffer[2048];
    while (count > 0)
    {
        int32_t size = SystemNative_PRead(in_fd, buffer, count < (int64_t)sizeof(buffer) ? (int32_t)count : (int32_t)sizeof(buffer), offset);
        if (size <= 0)
        {
            return ErrorOf(size);
        }
        int32_t part;
        int32_t error = SystemNative_Send(out_fd, buffer, size, 0, &part);
        if (error != Error_SUCCESS)
        {
            return *sent != 0 && error == Error_EAGAIN ? Error_SUCCESS : error;
        }
        *sent += part;
        offset += part;
        count -= part;
    }
    return Error_SUCCESS;
}

// Options.

static const struct { int32_t Level, Name; int PlatformLevel, PlatformName; } options[] =
{
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_ACCEPTCONN, SOL_SOCKET, SO_ACCEPTCONN},
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_REUSEADDR, SOL_SOCKET, SO_REUSEADDR},
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_KEEPALIVE, SOL_SOCKET, SO_KEEPALIVE},
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_DONTROUTE, SOL_SOCKET, SO_DONTROUTE},
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_BROADCAST, SOL_SOCKET, SO_BROADCAST},
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_OOBINLINE, SOL_SOCKET, SO_OOBINLINE},
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_SNDBUF, SOL_SOCKET, SO_SNDBUF},
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_RCVBUF, SOL_SOCKET, SO_RCVBUF},
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_ERROR, SOL_SOCKET, SO_ERROR},
    {SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_TYPE, SOL_SOCKET, SO_TYPE},
    {SocketOptionLevel_SOL_IP, SocketOptionName_SO_IP_TOS, IPPROTO_IP, IP_TOS},
    {SocketOptionLevel_SOL_IP, SocketOptionName_SO_IP_TTL, IPPROTO_IP, IP_TTL},
    {SocketOptionLevel_SOL_IP, SocketOptionName_SO_IP_MULTICAST_IF, IPPROTO_IP, IP_MULTICAST_IF},
    {SocketOptionLevel_SOL_IP, SocketOptionName_SO_IP_MULTICAST_TTL, IPPROTO_IP, IP_MULTICAST_TTL},
    {SocketOptionLevel_SOL_IP, SocketOptionName_SO_IP_MULTICAST_LOOP, IPPROTO_IP, IP_MULTICAST_LOOP},
    {SocketOptionLevel_SOL_TCP, SocketOptionName_SO_TCP_NODELAY, IPPROTO_TCP, TCP_NODELAY},
};

static bool ConvertOption(int32_t level, int32_t name, int* platformLevel, int* platformName)
{
    for (size_t i = 0; i < sizeof(options) / sizeof(options[0]); i++)
    {
        if (options[i].Level == level && options[i].Name == name)
        {
            *platformLevel = options[i].PlatformLevel;
            *platformName = options[i].PlatformName;
            return *platformName != -1;
        }
    }
    return false;
}

int32_t SystemNative_GetRawSockOpt(
    intptr_t socket, int32_t socketOptionLevel, int32_t socketOptionName, uint8_t* optionValue, int32_t* optionLen)
{
    socklen_t length = (socklen_t)*optionLen;
    int result = getsockopt((int)socket, socketOptionLevel, socketOptionName, optionValue, &length);
    *optionLen = (int32_t)length;
    return ErrorOf(result);
}

int32_t SystemNative_SetRawSockOpt(
    intptr_t socket, int32_t socketOptionLevel, int32_t socketOptionName, uint8_t* optionValue, int32_t optionLen)
{
    return ErrorOf(setsockopt((int)socket, socketOptionLevel, socketOptionName, optionValue, (socklen_t)optionLen));
}

// ExclusiveAddressUse is the opposite of ReuseAddress, as on the other Unix platforms.
static bool InvertOption(int32_t level, int32_t* name)
{
    bool invert = level == SocketOptionLevel_SOL_SOCKET && *name == SocketOptionName_SO_EXCLUSIVEADDRUSE;
    if (invert)
    {
        *name = SocketOptionName_SO_REUSEADDR;
    }
    return invert;
}

int32_t SystemNative_GetSockOpt(
    intptr_t socket, int32_t socketOptionLevel, int32_t socketOptionName, uint8_t* optionValue, int32_t* optionLen)
{
    int level, name;
    bool invert = InvertOption(socketOptionLevel, &socketOptionName);
    if (optionLen == NULL || *optionLen < 0)
    {
        return Error_EFAULT;
    }
    if (!ConvertOption(socketOptionLevel, socketOptionName, &level, &name))
    {
        return Error_ENOTSUP;
    }
    int value = 1;
    if (name == 0)
    {
        // See SystemNative_SetSockOpt.
        *optionLen = *optionLen < (int32_t)sizeof(value) ? *optionLen : (int32_t)sizeof(value);
        memcpy(optionValue, &value, (size_t)*optionLen);
        return Error_SUCCESS;
    }
    int32_t error = SystemNative_GetRawSockOpt(socket, level, name, optionValue, optionLen);
    if (error == Error_SUCCESS && level == SOL_SOCKET && *optionLen == sizeof(value))
    {
        memcpy(&value, optionValue, sizeof(value));
        value = name == SO_TYPE ? value == SOCK_STREAM ? SocketType_SOCK_STREAM : value == SOCK_DGRAM ? SocketType_SOCK_DGRAM : SocketType_SOCK_RAW
            : name == SO_REUSEADDR ? (value != 0) != invert : value;
        memcpy(optionValue, &value, sizeof(value));
    }
    return error;
}

int32_t SystemNative_SetSockOpt(
    intptr_t socket, int32_t socketOptionLevel, int32_t socketOptionName, uint8_t* optionValue, int32_t optionLen)
{
    int level, name, value;
    bool invert = InvertOption(socketOptionLevel, &socketOptionName);
    if (!ConvertOption(socketOptionLevel, socketOptionName, &level, &name))
    {
        return Error_ENOTSUP;
    }
    if (invert && optionLen == sizeof(value))
    {
        memcpy(&value, optionValue, sizeof(value));
        value = value == 0;
        optionValue = (uint8_t*)&value;
    }
    if (name == 0)
    {
        return Error_SUCCESS; // The SDK has no number for what its sockets always do, such as SO_BROADCAST on the 3DS.
    }
    return SystemNative_SetRawSockOpt(socket, level, name, optionValue, optionLen);
}

int32_t SystemNative_GetSocketErrorOption(intptr_t socket, int32_t* error)
{
    int value;
    socklen_t length = sizeof(value);
    if (getsockopt((int)socket, SOL_SOCKET, SO_ERROR, &value, &length) != 0)
    {
        return LastError();
    }
    *error = SystemNative_ConvertErrorPlatformToPal(ConvertSocketError(value));
    return Error_SUCCESS;
}

int32_t SystemNative_GetSocketType(
    intptr_t socket, int32_t* addressFamily, int32_t* socketType, int32_t* protocolType, int32_t* isListening)
{
    *addressFamily = AddressFamily_AF_INET;
    *protocolType = ProtocolType_PT_UNKNOWN;
    *isListening = 0;
    int32_t length = sizeof(*socketType);
    int32_t error = SystemNative_GetSockOpt(
        socket, SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_TYPE, (uint8_t*)socketType, &length);
    if (error != Error_SUCCESS)
    {
        *socketType = SocketType_UNKNOWN;
        return error;
    }
    *protocolType = *socketType == SocketType_SOCK_STREAM ? ProtocolType_PT_TCP
        : *socketType == SocketType_SOCK_DGRAM ? ProtocolType_PT_UDP : ProtocolType_PT_UNKNOWN;
    length = sizeof(*isListening);
    if (SystemNative_GetSockOpt(
            socket, SocketOptionLevel_SOL_SOCKET, SocketOptionName_SO_ACCEPTCONN, (uint8_t*)isListening, &length) != Error_SUCCESS)
    {
        *isListening = 0;
    }
    return Error_SUCCESS;
}

int32_t SystemNative_GetBytesAvailable(intptr_t socket, int32_t* available)
{
#ifdef FIONREAD
    int value = 0;
    int result = ioctl((int)socket, FIONREAD, &value);
    *available = value;
    if (result != 0 || value != 0 || !FIONREAD_MAY_DO_NOTHING)
    {
        return ErrorOf(result);
    }
#endif
#if !defined(FIONREAD) || FIONREAD_MAY_DO_NOTHING
    // At most the size of this buffer.
    char buffer[1024];
    struct pollfd polled = {.fd = (int)socket, .events = POLLIN};
    int peeked = poll(&polled, 1, 0);
    if (peeked > 0)
    {
        peeked = (int)recv((int)socket, buffer, sizeof(buffer), MSG_PEEK);
    }
    *available = peeked > 0 ? peeked : 0;
    return ErrorOf(peeked);
#endif
}

int32_t SystemNative_GetAtOutOfBandMark(intptr_t socket, int32_t* available)
{
    (void)socket;
    *available = 0;
    return Error_ENOTSUP;
}

int32_t SystemNative_GetLingerOption(intptr_t socket, LingerOption* option)
{
    struct linger value;
    socklen_t length = sizeof(value);
    if (getsockopt((int)socket, SOL_SOCKET, SO_LINGER, &value, &length) != 0)
    {
        return LastError();
    }
    *option = (LingerOption){value.l_onoff, value.l_linger};
    return Error_SUCCESS;
}

int32_t SystemNative_SetLingerOption(intptr_t socket, LingerOption* option)
{
    struct linger value;
    value.l_onoff = option->OnOff != 0;
    value.l_linger = option->Seconds < 32767 ? option->Seconds : 32767;
    return ErrorOf(setsockopt((int)socket, SOL_SOCKET, SO_LINGER, &value, sizeof(value)));
}

int32_t SystemNative_GetIPv4MulticastOption(intptr_t socket, int32_t multicastOption, IPv4MulticastOption* option)
{
    if (multicastOption != MulticastOption_MULTICAST_IF)
    {
        return Error_EINVAL;
    }
    struct in_addr address;
    socklen_t length = sizeof(address);
    if (getsockopt((int)socket, IPPROTO_IP, IP_MULTICAST_IF, &address, &length) != 0)
    {
        return LastError();
    }
    *option = (IPv4MulticastOption){.LocalAddress = address.s_addr};
    return Error_SUCCESS;
}

int32_t SystemNative_SetIPv4MulticastOption(intptr_t socket, int32_t multicastOption, IPv4MulticastOption* option)
{
    if (option->InterfaceIndex != 0)
    {
        return Error_ENOTSUP; // The interfaces only have addresses here.
    }
    struct ip_mreq value;
    value.imr_multiaddr.s_addr = option->MulticastAddress;
    value.imr_interface.s_addr = option->LocalAddress;
    if (multicastOption == MulticastOption_MULTICAST_IF)
    {
        return ErrorOf(setsockopt((int)socket, IPPROTO_IP, IP_MULTICAST_IF, &value.imr_interface, sizeof(value.imr_interface)));
    }
    int name = multicastOption == MulticastOption_MULTICAST_ADD ? IP_ADD_MEMBERSHIP : IP_DROP_MEMBERSHIP;
    return ErrorOf(setsockopt((int)socket, IPPROTO_IP, name, &value, sizeof(value)));
}

int32_t SystemNative_GetIPv6MulticastOption(intptr_t socket, int32_t multicastOption, IPv6MulticastOption* option)
{
    (void)socket;
    (void)multicastOption;
    (void)option;
    return Error_ENOTSUP;
}

int32_t SystemNative_SetIPv6MulticastOption(intptr_t socket, int32_t multicastOption, IPv6MulticastOption* option)
{
    return SystemNative_GetIPv6MulticastOption(socket, multicastOption, option);
}

int32_t SystemNative_PlatformSupportsDualModeIPv4PacketInfo(void) { return 0; }

int32_t SystemNative_GetControlMessageBufferSize(int32_t isIPv4, int32_t isIPv6)
{
    (void)isIPv4;
    (void)isIPv6;
    return 0;
}

int32_t SystemNative_TryGetIPPacketInformation(MessageHeader* messageHeader, int32_t isIPv4, IPPacketInformation* packetInfo)
{
    (void)messageHeader;
    (void)isIPv4;
    (void)packetInfo;
    return 0;
}

// The network interfaces, which these platforms do not list. HttpClient looks for changes of them, and goes on without.

uint32_t SystemNative_InterfaceNameToIndex(char* interfaceName)
{
    (void)interfaceName;
    return 0;
}

Error SystemNative_CreateNetworkChangeListenerSocket(intptr_t* retSocket)
{
    *retSocket = -1;
    errno = ENOTSUP;
    return Error_ENOTSUP;
}

Error SystemNative_ReadEvents(intptr_t sock, NetworkChangeEvent onNetworkChange)
{
    (void)sock;
    (void)onNetworkChange;
    return Error_ENOTSUP;
}

int32_t SystemNative_GetNetworkInterfaces(
    int32_t* interfaceCount, NetworkInterfaceInfo** interfaces, int32_t* addressCount, IpAddressInfo** addressList)
{
    *interfaceCount = *addressCount = 0;
    *interfaces = NULL;
    *addressList = NULL;
    errno = ENOTSUP;
    return -1;
}
