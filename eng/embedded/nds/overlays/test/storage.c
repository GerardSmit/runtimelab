// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <assert.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>

enum { FEATURE_MEDIUM_CANREAD = 1, NITROROM_ROOT_DIR = 0xf000, O_RDONLY = 0 };
typedef struct { int num_files; } NitroRom;
static NitroRom image = { 3 };
static struct { char** argv; } launch;
static struct { unsigned dldi_features, dldi_io_type; } info;
static unsigned char boot_header[0x90];
#define g_envNdsArgvHeader (&launch)
#define g_envExtraInfo (&info)
#define g_envAppNdsHeader boot_header

static char named[] = "fat:/games/test.nds";
static char root[] = "fat:/app.nds";
static char* args[] = { NULL, NULL };
static const char* expected;
static bool mounted, fat, available = true;
static int opened, reads, image_calls, id = 1, length = 128;

static bool dvmInit(bool chdir, unsigned pages, unsigned sectors)
{
    assert(!chdir && pages > 0 && sectors > 0);
    mounted = true;
    return fat;
}

static int open(const char* path, int mode)
{
    assert(mounted && fat && mode == O_RDONLY);
    if (!strcmp(path, "missing"))
        return -1;
    opened++;
    return !strcmp(path, "stale") ? 1 : !strcmp(path, "short") ? 2 : 3;
}

static int read(int fd, void* dest, unsigned length)
{
    assert(length <= sizeof(boot_header));
    reads++;
    memcpy(dest, boot_header, length);
    if (fd == 1)
        ((unsigned char*)dest)[0x48] ^= 1;
    return fd == 2 ? (int)length - 1 : (int)length;
}

static void close(int fd)
{
    assert(fd >= 1 && fd <= 3);
    opened--;
}

static NitroRom* nitroromGetSelf(void)
{
    assert(mounted && launch.argv[0] == expected);
    image_calls++;
    return available ? &image : NULL;
}

static int nitroromResolvePath(NitroRom* rom, unsigned dir, const char* path)
{
    assert(rom == &image && dir == NITROROM_ROOT_DIR && !strcmp(path, "banks.bin"));
    return id;
}

static int nitroromGetFileSize(NitroRom* rom, int file)
{
    assert(rom == &image && file == 1);
    return length;
}

#include "../storage.h"

static void check(char* arg, char* fallback, char* path, bool attempt, bool success)
{
    launch.argv = args;
    args[0] = arg;
    expected = path;
    mounted = false;
    image_calls = reads = 0;
    assert(nds_prepare_storage(fallback) == success);
    assert(args[0] == arg && !opened && mounted);
    assert(image_calls == (int)attempt && (fat || !reads));
}

int main(void)
{
    assert(!nds_prepare_storage(root));
    check(NULL, root, NULL, true, true);
    check(named, root, NULL, false, false);
    info.dldi_features = FEATURE_MEDIUM_CANREAD;
    check(NULL, root, NULL, false, false);

    fat = true;
    check(named, root, named, true, true);
    assert(reads == 1);
    check(NULL, root, root, true, true);
    check("", root, root, true, true);
    check("missing", root, root, true, true);
    check("stale", root, root, true, true);
    check("short", root, root, true, true);
    check(NULL, "stale", NULL, false, false);
    check(named, "missing", named, true, true);
    available = false;
    check("stale", root, root, true, false);
    available = true;
    id = -1;
    check(named, root, named, true, false);
    id = image.num_files;
    check(named, root, named, true, false);
    id = 1;
    length = 0;
    check(named, root, named, true, false);
    return 0;
}
