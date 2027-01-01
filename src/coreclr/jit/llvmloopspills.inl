// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//------------------------------------------------------------------------
// LoopSpillSinker: Move stores to the shadow frame in loops to the paths
// that use the frame.
//
// Notes:
//    A loop that moves references spills each new one, although often only
//    a GC poll or a call on a rare path looks at the frame. This treats a
//    slot of the frame as a variable: the value that the slot has at each
//    instruction that looks at it ("use") is put in SSA form, and the slot
//    gets this value right before the uses instead of at each new value.
//    So each use sees exactly the same slots as before. As with all code
//    in "shrinkWrapShadowFrame", nothing else looks at the frame.
//
//    The stores and uses of a slot form webs: a store belongs to the web of
//    each use it reaches. The stores of a web only move together, and only
//    if that lowers the number of stores that run, by the estimated
//    frequency of the blocks. No other web has a store between a store and
//    a use of this one, so that each web can be looked at on its own.
//
//    A call that throws out of the method is not a use of the slot of a
//    reference. Without EH, the method does not run again after it, so its
//    references are dead there, and the callee keeps its own arguments
//    alive. Only a pinned local keeps its object until the frame is gone.
//
class LoopSpillSinker
{
public:
    using GetStoreRange = llvm::function_ref<bool(Instruction&, uint64_t*, uint64_t*)>;
    using MayObserveFrame = llvm::function_ref<bool(Instruction&)>;
    using GetFrameOffset = llvm::function_ref<bool(Value*, uint64_t*)>;

    LoopSpillSinker(Function*       function,
                    llvm::LoopInfo& loops,
                    GetStoreRange   getStoreRange,
                    MayObserveFrame mayObserveFrame,
                    GetFrameOffset  getFrameOffset,
                    llvm::ArrayRef<unsigned> pinnedOffsets)
        : m_function(function)
        , m_loops(loops)
        , m_dataLayout(function->getParent()->getDataLayout())
        , m_getStoreRange(getStoreRange)
        , m_mayObserveFrame(mayObserveFrame)
        , m_getFrameOffset(getFrameOffset)
        , m_pinnedOffsets(pinnedOffsets)
    {
    }

    // "maxGrowth" is the number of stores that may be added for the slots of one web.
    void Run(unsigned maxGrowth)
    {
        if (!CollectAccesses())
        {
            return;
        }

        llvm::BranchProbabilityInfo probabilities(*m_function, m_loops);
        llvm::BlockFrequencyInfo frequencies(*m_function, probabilities, m_loops);
        for (const Slot& slot : m_slots)
        {
            if (CollectEvents(slot))
            {
                ComputeReachingDefs();
                for (uint64_t web : FindWebs())
                {
                    SinkWeb(web, frequencies, maxGrowth);
                }
                for (Instruction* store : m_deadStores)
                {
                    llvm::erase(m_accesses[m_blockIndices.lookup(store->getParent())], store);
                    store->eraseFromParent();
                }
                m_deadStores.clear();
            }
        }
    }

private:
    struct Slot
    {
        uint64_t Start;
        uint64_t End;
        Type* ValueType;
    };

    struct Def
    {
        Instruction* Inst;
        Value* Content;
        bool CanSink;
    };

    // A store to the slot, or an instruction that looks at it.
    struct Event
    {
        static const unsigned USE = UINT_MAX;

        Instruction* Inst;
        unsigned DefIndex;
        uint64_t ReachingDefs;
    };

    Function* m_function;
    llvm::LoopInfo& m_loops;
    const llvm::DataLayout& m_dataLayout;
    GetStoreRange m_getStoreRange;
    MayObserveFrame m_mayObserveFrame;
    GetFrameOffset m_getFrameOffset;
    llvm::ArrayRef<unsigned> m_pinnedOffsets;

    // The reachable blocks, in reverse post order.
    llvm::SmallVector<llvm::BasicBlock*, 32> m_blocks;
    llvm::DenseMap<llvm::BasicBlock*, unsigned> m_blockIndices;
    std::vector<llvm::SmallVector<Instruction*, 4>> m_accesses;
    llvm::SmallVector<Slot, 8> m_slots;

    // For the current slot.
    llvm::SmallVector<Def, 16> m_defs;
    std::vector<llvm::SmallVector<Event, 4>> m_events;
    llvm::SmallVector<Instruction*, 8> m_deadStores;

    //------------------------------------------------------------------------
    // CollectAccesses: Find the instructions that look at the frame or store
    // to it, and the slots that are stored to in loops.
    //
    // Return Value:
    //    Whether there is a slot to look at.
    //
    bool CollectAccesses()
    {
        if (m_loops.empty())
        {
            return false;
        }

        for (llvm::BasicBlock* block : llvm::ReversePostOrderTraversal<Function*>(m_function))
        {
            m_blockIndices[block] = static_cast<unsigned>(m_blocks.size());
            m_blocks.push_back(block);
            auto& accesses = m_accesses.emplace_back();
            bool inLoop = m_loops.getLoopFor(block) != nullptr;
            for (Instruction& inst : *block)
            {
                uint64_t start;
                uint64_t end;
                if (m_getStoreRange(inst, &start, &end))
                {
                    accesses.push_back(&inst);
                    auto* store = llvm::dyn_cast<llvm::StoreInst>(&inst);
                    if (inLoop && (store != nullptr) && llvm::none_of(m_slots, [&](const Slot& slot) {
                            return (slot.Start == start) && (slot.End == end);
                        }))
                    {
                        m_slots.push_back({start, end, store->getValueOperand()->getType()});
                    }
                }
                else if ((llvm::isa<llvm::CallBase>(inst) || inst.mayReadOrWriteMemory()) && m_mayObserveFrame(inst))
                {
                    // Other instructions, such as those that compute the shadow stack of a callee, only use the address.
                    if (!llvm::isa<llvm::CallBase>(inst) && inst.mayWriteToMemory())
                    {
                        // A store to an unknown place in the frame.
                        return false;
                    }
                    accesses.push_back(&inst);
                }
            }
        }
        return !m_slots.empty();
    }

    static bool IsThrow(Instruction* inst)
    {
        auto* call = llvm::dyn_cast<llvm::CallBase>(inst);
        if (call == nullptr)
        {
            return false;
        }
        Function* callee = call->getCalledFunction();
        return ((callee != nullptr) && callee->hasFnAttribute(llvm::Attribute::Cold)) ||
               llvm::isa_and_nonnull<llvm::UnreachableInst>(call->getNextNode());
    }

    //------------------------------------------------------------------------
    // CollectEvents: Find the stores to a slot and the instructions that look
    // at it.
    //
    // Return Value:
    //    Whether the value of the slot is known at each place.
    //
    bool CollectEvents(const Slot& slot)
    {
        static const unsigned MAX_DEFS = 64; // They are the bits of an integer.

        m_defs.clear();
        m_events.clear();
        m_events.resize(m_blocks.size());
        bool isDeadAtThrow = slot.ValueType->isPointerTy() && llvm::none_of(m_pinnedOffsets, [&](unsigned offset) {
            return (slot.Start <= offset) && (offset < slot.End);
        });
        for (unsigned i = 0; i < m_blocks.size(); i++)
        {
            for (Instruction* inst : m_accesses[i])
            {
                uint64_t start;
                uint64_t end;
                if (!m_getStoreRange(*inst, &start, &end))
                {
                    if (isDeadAtThrow && IsThrow(inst))
                    {
                        continue;
                    }
                    auto* load = llvm::dyn_cast<llvm::LoadInst>(inst);
                    if ((load == nullptr) || !m_getFrameOffset(load->getPointerOperand(), &start) ||
                        ((start < slot.End) &&
                         (slot.Start < start + m_dataLayout.getTypeStoreSize(load->getType()).getFixedValue())))
                    {
                        m_events[i].push_back({inst, Event::USE, 0});
                    }
                    continue;
                }
                if ((end <= slot.Start) || (slot.End <= start))
                {
                    continue;
                }

                Def def = {inst, nullptr, false};
                if (auto* store = llvm::dyn_cast<llvm::StoreInst>(inst))
                {
                    if ((start == slot.Start) && (end == slot.End) &&
                        (store->getValueOperand()->getType() == slot.ValueType))
                    {
                        def.Content = store->getValueOperand();
                        def.CanSink = true;
                    }
                }
                else if ((start <= slot.Start) && (slot.End <= end))
                {
                    // Zeroing of several slots, which stays in place.
                    auto* value = llvm::dyn_cast<llvm::ConstantInt>(llvm::cast<llvm::MemSetInst>(inst)->getValue());
                    if ((value != nullptr) && value->isZero())
                    {
                        def.Content = llvm::Constant::getNullValue(slot.ValueType);
                    }
                }
                if ((def.Content == nullptr) || (m_defs.size() == MAX_DEFS))
                {
                    return false;
                }
                m_events[i].push_back({inst, static_cast<unsigned>(m_defs.size()), 0});
                m_defs.push_back(def);
            }
        }
        return true;
    }

    static uint64_t GetMask(unsigned defIndex)
    {
        return uint64_t(1) << defIndex;
    }

    //------------------------------------------------------------------------
    // SolveForward: Solve a forward "may" data flow problem.
    //
    // Arguments:
    //    transfer - Gets the index of a block and the state at its start, and
    //               returns the state at its end
    //
    template <typename TState, typename TTransfer>
    void SolveForward(TTransfer transfer)
    {
        std::vector<TState> out(m_blocks.size());
        bool changed;
        do
        {
            changed = false;
            for (unsigned i = 0; i < m_blocks.size(); i++)
            {
                TState state = 0;
                for (llvm::BasicBlock* pred : llvm::predecessors(m_blocks[i]))
                {
                    auto index = m_blockIndices.find(pred);
                    if (index != m_blockIndices.end()) // Otherwise, it is unreachable.
                    {
                        state |= out[index->second];
                    }
                }
                state = transfer(i, state);
                changed |= state != out[i];
                out[i] = state;
            }
        } while (changed);
    }

    void ComputeReachingDefs()
    {
        SolveForward<uint64_t>([&](unsigned block, uint64_t state) {
            for (Event& event : m_events[block])
            {
                event.ReachingDefs = state;
                if (event.DefIndex != Event::USE)
                {
                    state = GetMask(event.DefIndex);
                }
            }
            return state;
        });
    }

    llvm::SmallVector<uint64_t, 16> FindWebs()
    {
        llvm::SmallVector<uint64_t, 16> webs;
        for (unsigned i = 0; i < m_defs.size(); i++)
        {
            webs.push_back(GetMask(i));
        }
        for (const auto& events : m_events)
        {
            for (const Event& event : events)
            {
                if (event.DefIndex != Event::USE)
                {
                    continue;
                }
                uint64_t merged = 0;
                llvm::erase_if(webs, [&](uint64_t web) {
                    bool reaches = (web & event.ReachingDefs) != 0;
                    merged |= reaches ? web : 0;
                    return reaches;
                });
                if (merged != 0)
                {
                    webs.push_back(merged);
                }
            }
        }
        return webs;
    }

    //------------------------------------------------------------------------
    // SinkWeb: Move the stores of a web to its uses, if that is better.
    //
    void SinkWeb(uint64_t web, const llvm::BlockFrequencyInfo& frequencies, unsigned maxGrowth)
    {
        uint64_t sunk = 0;
        unsigned sunkCount = 0;
        bool anyInLoop = false;
        llvm::BlockFrequency oldCost(0);
        for (unsigned i = 0; i < m_defs.size(); i++)
        {
            if (((web & GetMask(i)) != 0) && m_defs[i].CanSink)
            {
                llvm::BasicBlock* block = m_defs[i].Inst->getParent();
                sunk |= GetMask(i);
                sunkCount++;
                anyInLoop |= m_loops.getLoopFor(block) != nullptr;
                oldCost += frequencies.getBlockFreq(block);
            }
        }
        if (!anyInLoop)
        {
            return;
        }

        // A use needs a store if there is a path to it from a store that moves, without another use on it, which
        // would have stored the value already.
        llvm::SetVector<Instruction*> uses;
        SolveForward<unsigned char>([&](unsigned block, unsigned char isStale) {
            for (const Event& event : m_events[block])
            {
                if (event.DefIndex != Event::USE)
                {
                    isStale = (sunk & GetMask(event.DefIndex)) != 0;
                }
                else if (isStale)
                {
                    uses.insert(event.Inst);
                    isStale = false;
                }
            }
            return isStale;
        });

        // The estimates are rough, so ask for a clear gain.
        llvm::BlockFrequency newCost(0);
        for (Instruction* use : uses)
        {
            newCost += frequencies.getBlockFreq(use->getParent());
        }
        uint64_t maxCost = oldCost.getFrequency() - oldCost.getFrequency() / 4;
        if ((uses.size() > sunkCount + maxGrowth) || (newCost.getFrequency() > maxCost))
        {
            return;
        }

        // Keep the defs of the other webs too: SSA construction has to know where the value ends.
        auto* oldStore = llvm::cast<llvm::StoreInst>(m_defs[llvm::countr_zero(sunk)].Inst);
        Type* valueType = oldStore->getValueOperand()->getType();
        llvm::SSAUpdater updater;
        updater.Initialize(valueType, "spill");
        bool isEntrySet = false;
        for (unsigned i = 0; i < m_blocks.size(); i++)
        {
            for (const Event& event : llvm::reverse(m_events[i]))
            {
                if (event.DefIndex != Event::USE)
                {
                    updater.AddAvailableValue(m_blocks[i], m_defs[event.DefIndex].Content);
                    isEntrySet |= i == 0;
                    break;
                }
            }
        }
        if (!isEntrySet)
        {
            // Nothing was stored yet, so that the slot could have any value.
            updater.AddAvailableValue(m_blocks[0], llvm::Constant::getNullValue(valueType));
        }

        llvm::APInt offset(m_dataLayout.getIndexTypeSizeInBits(oldStore->getPointerOperandType()), 0);
        Value* address = oldStore->getPointerOperand()->stripAndAccumulateInBoundsConstantOffsets(m_dataLayout, offset);
        for (unsigned i = 0; i < m_blocks.size(); i++)
        {
            Value* content = nullptr;
            for (const Event& event : m_events[i])
            {
                if (event.DefIndex != Event::USE)
                {
                    content = m_defs[event.DefIndex].Content;
                }
                else if (uses.contains(event.Inst))
                {
                    if (content == nullptr)
                    {
                        content = updater.GetValueInMiddleOfBlock(m_blocks[i]);
                    }
                    llvm::IRBuilder<> builder(event.Inst);
                    Value* slot =
                        offset.isZero() ? address : builder.CreateInBoundsPtrAdd(address, builder.getInt(offset));
                    builder.CreateAlignedStore(content, slot, oldStore->getAlign());
                }
            }
        }
        for (unsigned i = 0; i < m_defs.size(); i++)
        {
            if ((sunk & GetMask(i)) != 0)
            {
                m_deadStores.push_back(m_defs[i].Inst);
            }
        }
    }
};
