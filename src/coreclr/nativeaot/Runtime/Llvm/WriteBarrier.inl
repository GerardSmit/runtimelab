// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Native LLVM uses C++ in place of the architecture-specific assembly write barriers.
FORCEINLINE void InlineWriteBarrier(void * dst, void * ref)
{
    ASSERT(((uint8_t*)dst >= g_lowest_address) && ((uint8_t*)dst < g_highest_address))

#ifdef FEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP
    // Background GC must revisit dirty pages even when the new reference is not ephemeral.
    uint8_t* writeWatch = VolatileLoadWithoutBarrier(&g_write_watch_table);
    if (writeWatch != nullptr)
    {
        uint8_t* entry = writeWatch + ((size_t)dst >> SoftwareWriteWatchAddressToTableByteIndexShift);
        if (*entry == 0)
            *entry = 0xFF;
    }
#endif

    if (((uint8_t*)ref >= g_ephemeral_low) && ((uint8_t*)ref < g_ephemeral_high))
    {
        // volatile is used here to prevent fetch of g_card_table from being reordered
        // with g_lowest/highest_address check above. See comment in code:gc_heap::grow_brick_card_tables.
        uint8_t* pCardByte = (uint8_t *)VolatileLoadWithoutBarrier(&g_card_table) + ((size_t)dst >> LOG2_CLUMP_SIZE);
        if (*pCardByte != 0xFF)
        {
            *pCardByte = 0xFF;
#ifdef FEATURE_MANUALLY_MANAGED_CARD_BUNDLES
            uint8_t* bundle = (uint8_t*)VolatileLoadWithoutBarrier(&g_card_bundle_table) + ((size_t)dst >> card_bundle_byte_shift);
            if (*bundle != 0xFF)
                *bundle = 0xFF;
#endif
        }
    }
}
