// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Freestanding MIPS o32 instruction test under qemu-mipsel.
extern void mix(const short*, const short*, short*);

void _start(void)
{
    short a[4], b[4], output[4];
    int bad = 0;
    for (int n = 0; n < 65536; n += 4)
    {
        for (int i = 0; i < 4; i++)
        {
            a[i] = (short)(n + i);
            b[i] = (short)((n + i) * 997 - 1234);
        }
        mix(a, b, output);
        for (int i = 0; i < 4; i++)
            bad |= output[i] != ((a[i] + b[i]) >> 1);
    }
    register int status __asm__("$4") = bad;
    __asm__ volatile("li $2,4001\nsyscall" : : "r"(status) : "$2", "memory");
    __builtin_unreachable();
}
