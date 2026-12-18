// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// A cross-lane shuffle on the dependency chain of a small AVX2 loop
// serializes successive iterations. Keep the two 128-bit lanes in separate
// registers when the entire recurrence can run without crossing lanes.
// The loads, stores and any faulting instructions stay outside this rewrite.
static void splitVectorRecurrence(llvm::BasicBlock* body)
{
    using namespace llvm;
    auto* fn = body->getParent();
    auto features = fn->getFnAttribute("target-features");
    if (!features.isValid() || !features.getValueAsString().contains("+avx2"))
        return;

    // Avoid an early optimization pass for ordinary lane-local arithmetic.
    bool extractsLane = false;
    for (auto& inst : *body)
    {
        auto* intrinsic = dyn_cast<IntrinsicInst>(&inst);
        if (intrinsic && intrinsic->getIntrinsicID() == Intrinsic::vector_extract &&
            intrinsic->getType()->getPrimitiveSizeInBits() == 128)
            extractsLane = true;
    }
    if (!extractsLane)
        return;

    // Collapse the marker argument temporaries and constant controls. This
    // pass preserves the CFG, including the loop and the fault continuation.
    legacy::FunctionPassManager passes(fn->getParent());
    passes.add(createInstructionCombiningPass());
    passes.doInitialization();
    passes.run(*fn);
    passes.doFinalization();

    // Each half of a shuffle must use at most one lane of each input.
    // The mask within the lane is unchanged apart from its base index.
    struct LaneShuffle
    {
        unsigned lane[2] = {0, 0};
        SmallVector<int, 16> mask;
    };
    DenseMap<Value*, std::array<LaneShuffle, 2>> shuffles;
    SmallVector<Instruction*, 16> ops;
    SmallVector<PHINode*, 4> phis;
    // Track which original PHI lanes can reach each result. A high-lane
    // extract followed by a high-lane insert does not cross the back edge.
    DenseMap<Value*, std::array<unsigned, 2>> origins;
    unsigned cost = 0;
    for (auto& inst : *body)
    {
        auto* type = dyn_cast<FixedVectorType>(inst.getType());
        if (!type)
            continue;
        unsigned bits = type->getPrimitiveSizeInBits().getFixedValue();
        if ((bits != 128 && bits != 256) || !type->getElementType()->isIntegerTy() ||
            type->getScalarSizeInBits() < 8 || !isPowerOf2_32(type->getNumElements()))
            return;

        if (auto* phi = dyn_cast<PHINode>(&inst))
        {
            if (bits != 256 || phi->getNumIncomingValues() != 2)
                return;
            phis.push_back(phi);
            origins[phi] = {1, 2};
        }
        else if (auto* shuffle = dyn_cast<ShuffleVectorInst>(&inst))
        {
            auto* src = cast<FixedVectorType>(shuffle->getOperand(0)->getType());
            unsigned count = 128 / type->getScalarSizeInBits();
            unsigned width = src->getNumElements();
            if (width != count && width != 2 * count)
                return;
            auto& halves = shuffles[shuffle];
            for (unsigned h = 0; h < bits / 128; h++)
            {
                bool used[2] = {};
                for (int index : shuffle->getShuffleMask().slice(h * count, count))
                {
                    if (index < 0)
                    {
                        halves[h].mask.push_back(PoisonMaskElem);
                        continue;
                    }
                    unsigned input = index / width;
                    unsigned lane = (index % width) / count;
                    if (used[input] && halves[h].lane[input] != lane)
                        return;
                    used[input] = true;
                    halves[h].lane[input] = lane;
                    halves[h].mask.push_back(input * count + index % count);
                    origins[shuffle][h] |= origins.lookup(shuffle->getOperand(input))[lane];
                }
            }
            cost++;
        }
        else if (isa<BitCastInst>(inst))
        {
            if (bits != 256)
                return;
        }
        else
        {
            switch (inst.getOpcode())
            {
                case Instruction::Add:
                case Instruction::Sub:
                case Instruction::And:
                case Instruction::Or:
                case Instruction::Xor:
                    cost++;
                    break;
                default:
                    return;
            }
        }
        if (!isa<PHINode>(inst))
        {
            for (Value* input : inst.operands())
            {
                if (!is_contained(ops, input) && !isa<PoisonValue>(input))
                    return;
                if (!isa<ShuffleVectorInst>(inst))
                {
                    auto source = origins.lookup(input);
                    origins[&inst][0] |= source[0];
                    origins[&inst][1] |= source[1];
                }
            }
        }
        ops.push_back(&inst);
    }

    // Limit register pressure and duplicated arithmetic. In particular,
    // a streaming loop with no loop-carried vector should always stay wide.
    if (phis.empty() || phis.size() > 2 || cost > 8)
        return;

    bool crosses = false;
    for (auto* phi : phis)
    {
        for (Value* input : phi->incoming_values())
        {
            auto source = origins.lookup(input);
            crosses |= (source[0] & 2) || (source[1] & 1);
        }
    }
    if (!crosses)
        return;
    for (auto* op : ops)
    {
        for (auto* user : op->users())
        {
            if (!is_contained(ops, user) && (!isa<PHINode>(user) || cast<PHINode>(user)->getParent() == body))
                return;
        }
    }

    DenseMap<Value*, std::array<Value*, 2>> parts;
    auto get = [&](Value* value, unsigned lane) -> Value* {
        if (isa<PoisonValue>(value))
            return PoisonValue::get(FixedVectorType::get(value->getType()->getScalarType(),
                                                         128 / value->getType()->getScalarSizeInBits()));
        return parts.find(value)->second[lane];
    };

    for (auto* op : ops)
    {
        IRBuilder<> ir(op);
        auto* halfType = FixedVectorType::get(op->getType()->getScalarType(), 128 / op->getType()->getScalarSizeInBits());
        auto& pair = parts[op];
        unsigned count = op->getType()->getPrimitiveSizeInBits().getFixedValue() / 128;
        for (unsigned h = 0; h < count; h++)
        {
            if (isa<PHINode>(op))
                pair[h] = ir.CreatePHI(halfType, 2);
            else if (isa<BitCastInst>(op))
                pair[h] = ir.CreateBitCast(get(op->getOperand(0), h), halfType);
            else if (isa<ShuffleVectorInst>(op))
            {
                auto& plan = shuffles.find(op)->second[h];
                pair[h] = ir.CreateShuffleVector(get(op->getOperand(0), plan.lane[0]),
                                                 get(op->getOperand(1), plan.lane[1]), plan.mask);
            }
            else
                pair[h] = ir.CreateBinOp(cast<BinaryOperator>(op)->getOpcode(), get(op->getOperand(0), h),
                                         get(op->getOperand(1), h));
        }
    }

    for (auto* phi : phis)
    {
        for (unsigned i = 0; i < 2; i++)
        {
            Value* value = phi->getIncomingValue(i);
            auto* pred = phi->getIncomingBlock(i);
            IRBuilder<> ir(pred->getTerminator());
            for (unsigned h = 0; h < 2; h++)
            {
                auto* part = cast<PHINode>(get(phi, h));
                auto* type = cast<FixedVectorType>(part->getType());
                Value* incoming = parts.count(value) ? get(value, h)
                    : ir.CreateExtractVector(type, value, ir.getInt64(h * type->getNumElements()));
                part->addIncoming(incoming, pred);
            }
        }
    }

    IRBuilder<> ir(body->getTerminator());
    for (auto* op : ops)
    {
        if (any_of(op->users(), [&](User* user) { return !is_contained(ops, user); }))
        {
            Value* joined = get(op, 0);
            if (op->getType() != joined->getType())
                joined = ir.CreateShuffleVector(joined, get(op, 1),
                    llvm::to_vector(llvm::seq<int>(0, cast<FixedVectorType>(op->getType())->getNumElements())));
            op->replaceUsesOutsideBlock(joined, body);
        }
        op->dropAllReferences();
    }
    for (auto* op : ops)
        op->eraseFromParent();
}
