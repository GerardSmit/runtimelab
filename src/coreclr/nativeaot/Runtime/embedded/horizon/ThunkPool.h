// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The ARM11 cannot map writable memory as code. Supply four fixed blocks
// of Thumb entry points, each paired with a separate writable data block.
// ThunkPool.cs uses eight bytes per entry and reserves the final data word
// for a common stub. The last code slot instead switches back to ARM mode.
static constexpr size_t BlockSize = 512;
static constexpr size_t BlockCount = 4;
static constexpr size_t SlotsPerBlock = 63;
static_assert((SlotsPerBlock + 1) * 2 * sizeof(void*) == BlockSize);
alignas(BlockSize) static uintptr_t s_horizonThunkData[BlockCount * BlockSize / sizeof(uintptr_t)];
extern "C" uint8_t RhpHorizonThunks[];
extern PLATFORM_THREAD_LOCAL intptr_t tls_thunkData;

extern "C" uintptr_t RhpHorizonThunkTarget(uintptr_t pc)
{
    size_t offset = pc - 4 - (uintptr_t)RhpHorizonThunks;
    uintptr_t* slot = &s_horizonThunkData[offset / sizeof(uintptr_t)];
    tls_thunkData = slot[0];
    return slot[1];
}

// mov ip, pc captures the slot address + 4. Preserve integer, VFP and stack
// arguments (including the shadow stack), then tail-call the managed target.
asm(
    ".pushsection .text.RhpHorizonThunks,\"ax\",%progbits\n"
    ".syntax unified\n"
    ".balign 512\n"
    ".global RhpHorizonThunks\n"
    "RhpHorizonThunks:\n"
    ".rept 4\n"
    ".thumb\n"
    ".rept 63\n"
    "mov ip, pc\n"
    "b.n 1f\n"
    "nop\n"
    "nop\n"
    ".endr\n"
    "1: bx pc\n"
    "nop\n"
    ".arm\n"
    "b 2f\n"
    ".endr\n"
    "2: push {r0-r3, r4, lr}\n"
    "vpush {d0-d7}\n"
    "mov r0, ip\n"
    "bl RhpHorizonThunkTarget\n"
    "mov ip, r0\n"
    "vpop {d0-d7}\n"
    "pop {r0-r3, r4, lr}\n"
    "bx ip\n"
    ".popsection\n");

extern "C" HRESULT RhAllocateThunksMapping(void** mapping)
{
    // ThunkBlocks serializes allocation. Never alias an exhausted mapping.
    static bool allocated;
    if (allocated)
        return E_OUTOFMEMORY;
    allocated = true;
    *mapping = RhpHorizonThunks;
    return S_OK;
}

extern "C" int RhpGetNumThunkBlocksPerMapping() { return BlockCount; }
extern "C" int RhpGetNumThunksPerBlock() { return SlotsPerBlock; }
extern "C" int RhpGetThunkSize() { return 8; }
extern "C" int RhpGetThunkBlockSize() { return BlockSize; }
extern "C" void* RhpGetThunksBase() { return RhpHorizonThunks; }
extern "C" void* RhGetCommonStubAddress() { return nullptr; }
extern "C" void* RhpGetThunkDataBlockAddress(void* stub)
{
    size_t block = ((uintptr_t)stub - (uintptr_t)RhpHorizonThunks) / BlockSize;
    return (uint8_t*)s_horizonThunkData + block * BlockSize;
}
extern "C" void* RhpGetThunkStubsBlockAddress(void* data)
{
    size_t block = ((uintptr_t)data - (uintptr_t)s_horizonThunkData) / BlockSize;
    return RhpHorizonThunks + block * BlockSize;
}
