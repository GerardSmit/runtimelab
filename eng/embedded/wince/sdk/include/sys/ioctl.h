// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef __WINCE_SYS_IOCTL_H__
#define __WINCE_SYS_IOCTL_H__

#define FIONBIO 0x8004667e
#define FIONREAD 0x4004667f

// Only for sockets.
int ioctl(int fd, unsigned long request, ...);

#endif // __WINCE_SYS_IOCTL_H__
