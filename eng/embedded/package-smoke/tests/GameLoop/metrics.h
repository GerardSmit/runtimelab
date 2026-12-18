// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Included by the package host for the GameLoop benchmark only.
#include <malloc.h>
#include <stdint.h>

extern void EmbeddedGetWindowCommitValues(uint64_t* limit, uint64_t* used);
extern void EmbeddedPlatformGetCommitValues(uint64_t* limit, uint64_t* used);

enum { RowCount = 5, Columns = 20 };
// Read by symbol from the ARM9 RAM dump or from the Citra SD card.
int game_rows[RowCount][Columns];

int game_config(int key)
{
    if (key == 1) return GAME_FRAMES;
#ifdef DS
    return 1;
#else
    return 4;
#endif
}

static int peakWindow, peakProcess;
void game_observe(int reset)
{
    uint64_t window, committed;
    EmbeddedGetWindowCommitValues(&window, &committed);
    if (reset || (int)committed > peakWindow) peakWindow = (int)committed;
#ifdef CTR
    uint64_t limit, used;
    EmbeddedPlatformGetCommitValues(&limit, &used);
    if (reset || (int)used > peakProcess) peakProcess = (int)used;
#endif
}

void game_record(int mode, int frames, int hash, int allocated, int live, int peak,
                 int gen0, int gen1, int gen2, int elapsed, int worst, int late, int gcWorst)
{
    if ((unsigned)mode >= RowCount) return;
    uint64_t window, committed, limit, used;
    EmbeddedGetWindowCommitValues(&window, &committed);
    EmbeddedPlatformGetCommitValues(&limit, &used);
    struct mallinfo info = mallinfo();
    int row[Columns] = { mode, frames, hash, allocated, live, peak, gen0, gen1, gen2,
                         elapsed, worst, late, gcWorst, (int)window, (int)committed,
                         info.uordblks, info.arena, (int)used, peakWindow, peakProcess };
    for (int i = 0; i < Columns; ++i)
        game_rows[mode][i] = row[i];
    printf("%d: %d B %d GC %d ms\n", mode, allocated, gen0, elapsed);
#ifdef CTR
    FILE* log = fopen("sdmc:/game.bin", "wb");
    if (log)
    {
        fwrite(game_rows, sizeof(game_rows), 1, log);
        fclose(log);
    }
#endif
}
