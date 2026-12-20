// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

static void TestCompactHeaders(IGCHeap* pGCHeap)
{
    static_assert(sizeof(void*) == 4);
    // One method table pointer and one integer. Alternate live and dead
    // objects, then place pinned objects immediately beside live neighbors.
    static MethodTable tiny;
    tiny.m_baseSize = 12;
    const int count = 2048;
    OBJECTHANDLE handles[count];
    Object* addresses[count];
    int moved = 0;
    for (int pass = 0; pass < 16; pass++)
    {
        for (int i = 0; i < count; ++i)
        {
            if (pass % 2 == 0 || (i % 7) == 1)
                AllocateObject(&tiny);
            Object* obj = AllocateObject(&tiny);
            ((int*)obj)[1] = 0x12560000 + i;
            addresses[i] = obj;
            int kind = i % 23 == 3 ? HNDTYPE_PINNED : HNDTYPE_DEFAULT;
            handles[i] = HndCreateHandle(g_HandleTableMap.pBuckets[0]->pTable[GetCurrentThreadHomeHeapNumber()], kind, obj);
            assert(handles[i]);
        }
        pGCHeap->GarbageCollect(2, false, collection_blocking | collection_compacting);
        for (int i = 0; i < count; ++i)
        {
            Object* obj = HndFetchHandle(handles[i]);
            assert(obj->RawGetMethodTable() == &tiny);
            assert(((int*)obj)[1] == 0x12560000 + i);
            int kind = i % 23 == 3 ? HNDTYPE_PINNED : HNDTYPE_DEFAULT;
            if (kind == HNDTYPE_PINNED)
                assert(obj == addresses[i]);
            if (obj != addresses[i])
                ++moved;
            HndDestroyHandle(HndGetHandleTable(handles[i]), kind, handles[i]);
        }
    }
    printf("Relocated %d compact objects\n", moved);
    assert(moved > 0);
    // A reference in the second word must be scanned even though the
    // descriptor is relative to the original three-word logical size.
    static struct
    {
        CGCDescSeries series;
        size_t count;
        MethodTable mt;
    } link;
    link.count = 1;
    link.mt.m_baseSize = 12;
    link.mt.m_flags = MTFlag_ContainsGCPointers;
    link.series.SetSeriesOffset(4);
    link.series.SetSeriesCount(1);
    link.series.seriessize -= link.mt.m_baseSize;

    Object* head = AllocateObject(&link.mt);
    auto table = g_HandleTableMap.pBuckets[0]->pTable[GetCurrentThreadHomeHeapNumber()];
    OBJECTHANDLE root = HndCreateHandle(table, HNDTYPE_DEFAULT, head);
    const int length = 4096;
    for (int i = 1; i < length; i++)
    {
        AllocateObject(&tiny);
        Object* next = AllocateObject(&link.mt);
        WriteBarrier(((Object**)next) + 1, HndFetchHandle(root));
        HndAssignHandle(root, next);
    }
    for (int gen = 0; gen <= 2; gen++)
    {
        pGCHeap->GarbageCollect(gen, false, collection_blocking | collection_compacting);
        Object* node = HndFetchHandle(root);
        for (int i = 0; i < length; ++i)
        {
            assert(node && node->RawGetMethodTable() == &link.mt);
            node = ((Object**)node)[1];
        }
        assert(node == nullptr);
    }
    HndDestroyHandle(table, HNDTYPE_DEFAULT, root);

    // Check both alignment biases, including the slow path that inserts a
    // 12-byte free array. Force a collection while handles keep objects live.
    auto context = GetThread()->GetAllocContext();
    for (unsigned i = 0; i < 64; i++)
    {
        unsigned bias = (i & 1) ? GC_ALLOC_ALIGN8_BIAS : 0;
        Object* obj = pGCHeap->Alloc(context, 8, GC_ALLOC_ALIGN8 | bias);
        assert(obj && ((uintptr_t)obj & 7) == (bias ? 4 : 0));
        obj->RawSetMethodTable(&tiny);
        handles[i] = HndCreateHandle(table, HNDTYPE_DEFAULT, obj);
    }
    pGCHeap->GarbageCollect(2, false, collection_blocking | collection_compacting);
    for (unsigned i = 0; i < 64; i++)
    {
        Object* obj = HndFetchHandle(handles[i]);
        assert(((uintptr_t)obj & 7) == ((i & 1) ? 4 : 0));
        HndDestroyHandle(table, HNDTYPE_DEFAULT, handles[i]);
    }

    static MethodTable finalizable;
    finalizable.m_baseSize = 12;
    finalizable.m_flags = MTFlag_HasFinalizer;
    Object* obj = pGCHeap->Alloc(context, 12, GC_ALLOC_FINALIZE);
    assert(obj);
    obj->RawSetMethodTable(&finalizable);
    ((int*)obj)[1] = 123;
    root = HndCreateHandle(table, HNDTYPE_DEFAULT, obj);
    pGCHeap->SetFinalizationRun(obj);
    pGCHeap->GarbageCollect(2, false, collection_blocking | collection_compacting);
    obj = HndFetchHandle(root);
    assert(((int*)obj)[1] == 123);
    assert(obj->GetHeader()->GetBits() & BIT_SBLK_FINALIZER_RUN);
    bool registered = pGCHeap->RegisterForFinalization(-1, obj);
    assert(registered && !(obj->GetHeader()->GetBits() & BIT_SBLK_FINALIZER_RUN));
    HndDestroyHandle(table, HNDTYPE_DEFAULT, root);

    // Larger than the smallest UOH segment. Exercise growth and array sizing
    // for both large and pinned objects, one live allocation at a time.
    static MethodTable bytes;
    bytes.m_baseSize = 12;
    bytes.m_flags = MTFlag_HasComponentSize | MTFlag_IsArray | 1;
    constexpr size_t lengthInBytes = 300 * 1024;
    for (int kind = 0; kind < 2; ++kind)
    {
        pGCHeap->GarbageCollect(2, false, collection_blocking | collection_compacting);
        Object* array = pGCHeap->Alloc(context, lengthInBytes + 8,
            GC_ALLOC_LARGE_OBJECT_HEAP | (kind ? GC_ALLOC_PINNED_OBJECT_HEAP : 0));
        assert(array);
        array->RawSetMethodTable(&bytes);
        ((uint32_t*)array)[1] = lengthInBytes;
        ((uint8_t*)array)[lengthInBytes + 7] = 123;
        root = HndCreateHandle(table, HNDTYPE_DEFAULT, array);
        pGCHeap->GarbageCollect(2, false, collection_blocking | collection_compacting);
        Object* live = HndFetchHandle(root);
        assert(live->RawGetMethodTable() == &bytes);
        assert(((uint8_t*)live)[lengthInBytes + 7] == 123);
        assert(!kind || live == array);
        HndDestroyHandle(table, HNDTYPE_DEFAULT, root);
    }
}
