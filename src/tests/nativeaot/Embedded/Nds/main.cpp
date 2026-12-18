// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <nds.h>
#include <stdio.h>
#ifdef NAOT_NDS_INTEGER_IO
#define probePrint iprintf
#else
#define probePrint printf
#endif

#ifdef NAOT_NDS_BENCHMARK
#include <calico/system/tick.h>
// Inspect these symbols in emulator RAM after the PASS line appears.
volatile unsigned int nds_ticks[9];
volatile unsigned int nds_tick_frequency;
volatile unsigned int nds_complete;
#endif

extern "C" int nds_probe(int seed);

// Ask Calico to place the main stack in main memory instead of DTCM.
unsigned int __stacksize__ = 64 * 1024;

int main()
{
    consoleDemoInit();
    probePrint("NativeAOT-LLVM  DS / DS Lite\n");
    probePrint("ARM9  |  allocation + GC\n");
    int result = nds_probe(13);
#ifdef NAOT_NDS_BENCHMARK
    tickInit();
    nds_tick_frequency = TICK_FREQ;
    for (unsigned i = 0; i < 9 && result == 0; ++i)
    {
        unsigned start = tickGetCount();
        for (int j = 0; j < 4 && result == 0; ++j)
            result = nds_probe(13 + i * 4 + j);
        nds_ticks[i] = (unsigned)tickGetCount() - start;
    }
#endif
    if (result == 0)
    {
        probePrint("PASS  1024 nodes + identity\n");
#ifdef NAOT_NDS_BENCHMARK
        for (unsigned ticks : nds_ticks)
            probePrint("%u ", ticks);
        nds_complete = 1;
#endif
    }
    else
        probePrint("FAIL  %d\n", result);
    for (;;)
        swiWaitForVBlank();
}
