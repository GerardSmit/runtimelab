// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef __WINCE_POLL_H__
#define __WINCE_POLL_H__

#define POLLIN 0x01
#define POLLPRI 0x02
#define POLLOUT 0x04
#define POLLERR 0x08
#define POLLHUP 0x10
#define POLLNVAL 0x20

typedef unsigned int nfds_t;
struct pollfd { int fd; short events, revents; };

// Only for sockets, and for 64 at most.
int poll(struct pollfd* sockets, nfds_t count, int milliseconds);

#endif // __WINCE_POLL_H__
