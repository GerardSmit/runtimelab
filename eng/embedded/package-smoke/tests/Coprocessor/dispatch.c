// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Standalone DS test only. The ARM7 service replaces the packaged Calico
// service image for this ROM. The ARM9 retains ownership of the shared block.
#include <calico.h>
#include <calico/nds/pxi.h>
#include <calico/system/mailbox.h>
#include <calico/system/tick.h>

enum { Samples = 256, Rounds = 256 };
typedef struct
{
    short left[Samples], right[Samples], output[Samples];
} Block;

#ifdef ARM7
extern void mix(const short*, const short*, short*);

int main(void)
{
    pmInit();
    Mailbox mailbox;
    u32 slot;
    mailboxPrepare(&mailbox, &slot, 1);
    pxiSetMailbox(PxiChannel_User0, &mailbox);
    for (;;)
    {
        u32 address = mailboxRecv(&mailbox);
        if (address == 0)
        {
            pxiReply(PxiChannel_User0, 0);
            continue;
        }
        if (address < 0x02000000 || address > 0x02400000 - sizeof(Block) || (address & 31))
        {
            pxiReply(PxiChannel_User0, 0);
            continue;
        }
        Block* block = (Block*)address;
        for (int i = 0; i < Samples; i += 4)
            mix(block->left + i, block->right + i, block->output + i);
        pxiReply(PxiChannel_User0, Samples);
    }
}
#else
#include <calico/arm/cache.h>

static Block block __attribute__((aligned(32)));
volatile int smoke_result = -2;
volatile unsigned elapsed_ticks, local_ticks, ipc_ticks;
static volatile short local[Samples];

int main(void)
{
    tickInit();
    pxiWaitRemote(PxiChannel_User0);
    for (int round = 0; round < Rounds; round++)
    {
        for (int i = 0; i < Samples; i++)
        {
            block.left[i] = (short)(round * Samples + i);
            block.right[i] = (short)(i * 997 - round);
            block.output[i] = 0;
        }
        u64 start = tickGetCount();
        for (int i = 0; i < Samples; i++)
            local[i] = (short)((block.left[i] + block.right[i]) >> 1);
        local_ticks += tickGetCount() - start;
        start = tickGetCount();
        pxiSendAndReceive(PxiChannel_User0, 0);
        ipc_ticks += tickGetCount() - start;
        start = tickGetCount();
        armDCacheFlush(&block, sizeof(block));
        u32 result = pxiSendAndReceive(PxiChannel_User0, (u32)&block);
        armDCacheInvalidate(&block, sizeof(block));
        elapsed_ticks += tickGetCount() - start;
        if (result != Samples) { smoke_result = 1; break; }
        for (int i = 0; i < Samples; i++)
            if (block.output[i] != local[i])
            {
                smoke_result = 2;
                break;
            }
        if (smoke_result != -2) break;
    }
    if (smoke_result == -2) smoke_result = 100;
    for (;;) threadWaitForVBlank();
}
#endif
