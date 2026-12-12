// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The helper only needs immutable sizes and GC descriptors from the
// runtime. Allocation, handle processing and publishing free lists stay
// on the thread that owns the managed heap.
struct SweepPlan
{
    SmallBlock* owner;
    Ages age;
    uint32_t bytes[max_generation + 1];
    size_t promoted;
    uint16_t count;
    uint16_t end;
    uint16_t holes;
    uint8_t youngest;
    uint8_t oldest;
    struct Hole
    {
        uint16_t offset;
        uint16_t length;
    };
    Hole runs[128];

    bool Add(uint8_t* object, unsigned generation);
};

static constexpr size_t MaxPlans = 128;
SweepPlan* m_plans = nullptr;
size_t m_planCount = 0;
size_t m_planIndex = 0;
Block* m_workerHead = nullptr;
MethodTable* m_freeType = nullptr;
uint32_t* m_workerCursor = nullptr;
size_t m_scratchBytes = 0;
Block** m_snapshotDirectory = nullptr;
size_t m_snapshotSlots = 0;
SmallBlock* m_sealed[BinCount] = {};
unsigned m_job = 0;
bool m_dispatched = false;
bool StartMark();
bool StartSweep();
void Dispatch(unsigned job);
bool JoinWorker(bool interrupt);
void TraceCandidate(uint8_t** slot, Work& next, Block* hint);
void PlanSweep();
bool ApplyPlan(Block* owner);
