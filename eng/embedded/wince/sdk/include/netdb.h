// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef __WINCE_NETDB_H__
#define __WINCE_NETDB_H__

#include <sys/socket.h>

struct hostent
{
    char* h_name;
    char** h_aliases;
    short h_addrtype, h_length;
    char** h_addr_list;
};

// h_errno after a failure.
#define HOST_NOT_FOUND 1
#define TRY_AGAIN 2
#define NO_RECOVERY 3
#define NO_DATA 4

extern int h_errno;
struct hostent* gethostbyname(const char* name);
struct hostent* gethostbyaddr(const void* address, socklen_t length, int family);

#endif // __WINCE_NETDB_H__
