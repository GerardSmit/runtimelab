// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The types that <dirent.h> of newlib takes from the system. posix.c has the functions.

#pragma once
#include <limits.h>

#define DT_UNKNOWN 0
#define DT_DIR 4
#define DT_REG 8

typedef struct wince_directory DIR;

struct dirent
{
    unsigned char d_type;
    char d_name[260 * 3]; // MAX_PATH UTF-16 units as UTF-8
};
