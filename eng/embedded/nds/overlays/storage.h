// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The launcher's argv[0] can be missing or stale. Compare the ARM9, ARM7,
// FNT and FAT locations before letting Calico interpret a fallback file
// using the in-memory header. The argv block reuses header space at 0x70.
static bool nds_matches_image(const char* path)
{
    if (!path || !*path)
        return false;

    int fd = open(path, O_RDONLY);
    if (fd < 0)
        return false;

    unsigned char header[0x50];
    int length = read(fd, header, sizeof(header));
    close(fd);
    return length == sizeof(header) &&
        memcmp(header + 0x20, (const unsigned char*)g_envAppNdsHeader + 0x20, 0x30) == 0;
}

// Open the image before a preload or managed entry point can fault in code.
// Calico caches the handle. The asset driver can mount the same NitroRom.
int nds_prepare_storage(const char* fallback)
{
    char** args = g_envNdsArgvHeader->argv;
    if (!args)
    {
        puts("Missing launch arguments");
        return 0;
    }

    char* original = args[0];
    const unsigned dldi = g_envExtraInfo->dldi_features;
    printf("Storage %08lx\n", (unsigned long)g_envExtraInfo->dldi_io_type);
    // Four 2 KiB pages keep the filesystem cache within the ARM9 budget.
    // Avoid changing the working directory before resolving a relative path.
    if (dvmInit(false, 4, 4))
    {
        if (!nds_matches_image(original))
        {
            if (!nds_matches_image(fallback))
            {
                printf("Cannot find this ROM.\nUse %s\n", fallback);
                return 0;
            }
            args[0] = (char*)fallback;
        }
    }
    else if (original || (dldi & FEATURE_MEDIUM_CANREAD))
    {
        puts("FAT mount failed.\nCheck DLDI and microSD.");
        return 0;
    }

    // Only a direct card boot has neither a DLDI volume nor a launch path.
    NitroRom* image = nitroromGetSelf();
    args[0] = original;
    if (!image)
    {
        puts("Cannot open NitroFS");
        return 0;
    }

    int id = nitroromResolvePath(image, NITROROM_ROOT_DIR, "banks.bin");
    if (id < 0 || id >= image->num_files || !nitroromGetFileSize(image, id))
    {
        puts("Missing code banks");
        return 0;
    }

    puts("Storage ready");
    return 1;
}
