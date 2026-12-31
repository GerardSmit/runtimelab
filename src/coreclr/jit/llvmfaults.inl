// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

static llvm::CallBrInst* createFaultingCall(llvm::IRBuilder<>& builder, Type* resultType, ArrayRef<Value*> args,
                                            StringRef instruction, StringRef constraints, llvm::BasicBlock* success,
                                            llvm::BasicBlock* recovery, bool load)
{
    auto* source = builder.GetInsertBlock();

    // See Runtime/Llvm/FaultMap.inl. Keep read faults and division traps
    // separate. Each record contains two self-relative 32-bit displacements.
    std::string text = instruction.str();
    text += "\n.pushsection ";
    text += load ? "llvmnull" : "llvmdiv";
    text += source->getModule()->getTargetTriple().isOSWindows() ? "$$M,\"dr\"" : ",\"aR\",@progbits";
    text += "\n.balign 8\n.long 0b - .\n.long ";
    text += load ? "${2:l}" : "${4:l}";
    text += " - .\n.popsection";

    Type* argTypes[2];
    assert(args.size() <= ArrLen(argTypes));
    for (unsigned i = 0; i < args.size(); i++)
        argTypes[i] = args[i]->getType();
    FunctionType* type = FunctionType::get(resultType, ArrayRef<Type*>(argTypes, args.size()), false);
    llvm::InlineAsm* operation = llvm::InlineAsm::get(type, text, constraints, /* hasSideEffects */ true);
    llvm::CallBrInst* result = builder.CreateCallBr(type, operation, success, {recovery}, args);
    if (load)
    {
        // The address is a memory operand, so that LLVM can make its offset part of the instruction.
        result->addParamAttr(0, llvm::Attribute::get(source->getContext(), llvm::Attribute::ElementType, resultType));
    }

    // Describe the memory the instruction reads instead of clobbering all memory, so that other loads and
    // stores can still be combined and moved across the check. A load reads only through its address
    // argument and a division reads no memory. The side effect keeps the machine scheduler from moving
    // memory accesses across the instruction, which has no memory operand at that level.
    result->setMemoryEffects(load ? llvm::MemoryEffects::argMemOnly(llvm::ModRefInfo::Ref)
                                  : llvm::MemoryEffects::none());
    result->setDoesNotThrow();
    return result;
}

// Fold the check into the first unaligned vector read. The fault table
// transfers control to the same cold shadow-frame setup as the branch.
static bool foldVectorNullCheck(llvm::BasicBlock* entry, llvm::BasicBlock* success, llvm::BasicBlock* recovery,
                                Value* address)
{
    auto* load = llvm::dyn_cast<llvm::LoadInst>(&success->front());
    if (!load || !load->isSimple() || (load->getPointerOperand() != address))
        return false;

    auto* aggregate = llvm::dyn_cast<llvm::StructType>(load->getType());
    if (aggregate && (!aggregate->isPacked() || (aggregate->getNumElements() != 1)))
        return false;
    auto* vector = llvm::dyn_cast<llvm::FixedVectorType>(aggregate ? aggregate->getElementType(0) : load->getType());
    if (!vector || !vector->getElementType()->isIntegerTy())
        return false;

    auto attr = entry->getParent()->getFnAttribute("target-features");
    StringRef features = attr.isValid() ? attr.getValueAsString() : StringRef();
    bool avx = features.contains("+avx,") || features.ends_with("+avx") || features.contains("+avx2");
    uint64_t bits = vector->getPrimitiveSizeInBits().getFixedValue();
    if (bits != 128 && !(avx && bits == 256))
        return false;

    llvm::IRBuilder<> builder(entry);
    Value* value = createFaultingCall(builder, vector, {address}, avx ? "0: vmovdqu $1, $0" : "0: movdqu $1, $0",
                                     "=x,*m,!i", success, recovery, true);
    builder.SetInsertPoint(load);
    if (aggregate)
        value = builder.CreateInsertValue(llvm::PoisonValue::get(aggregate), value, 0);
    load->replaceAllUsesWith(value);
    load->eraseFromParent();
    return true;
}

// A Windows x64 function reserves outgoing argument space even for a
// call that can only happen on a fault. Tail-transfer the isolated throw
// path so that the normal path needs no native frame either.
static void outlineNullThrow(llvm::BasicBlock* check, Value* shadow)
{
    Function* method = check->getParent();
    if (!method->getReturnType()->isVoidTy() || method->getSubprogram() || method->hasPersonalityFn() ||
        !method->getParent()->getTargetTriple().isOSWindows() || !method->doesNotThrow())
        return;

    llvm::SmallVector<llvm::BasicBlock*, 8> cold{check};
    for (unsigned i = 0; i < cold.size(); i++)
    {
        if (cold.size() > 8 || cold[i]->hasAddressTaken())
            return;
        for (auto* succ : llvm::successors(cold[i]))
        {
            if (!llvm::is_contained(cold, succ))
                cold.push_back(succ);
        }
    }

    // Only the shadow stack may cross this boundary. In particular,
    // a shared exception return block must stay in the original method.
    for (auto* block : cold)
    {
        if (block != check)
        {
            for (auto* pred : llvm::predecessors(block))
            {
                if (!llvm::is_contained(cold, pred))
                    return;
            }
        }

        for (Instruction& inst : *block)
        {
            for (Value* operand : inst.operands())
            {
                auto* def = llvm::dyn_cast<Instruction>(operand);
                if ((def && !llvm::is_contained(cold, def->getParent())) ||
                    (llvm::isa<llvm::Argument>(operand) && operand != shadow))
                    return;
            }
        }
    }

    auto* type = FunctionType::get(method->getReturnType(), {shadow->getType()}, false);
    auto* thunk = Function::Create(type, Function::InternalLinkage, method->getName() + ".null", method->getParent());
    thunk->setCallingConv(method->getCallingConv());
    thunk->setDoesNotThrow();
    thunk->setUWTableKind(method->getUWTableKind());
    thunk->addFnAttr(llvm::Attribute::NoInline);
    thunk->addFnAttr(llvm::Attribute::Cold);
    auto* start = llvm::BasicBlock::Create(method->getContext(), "", thunk);
    start->splice(start->end(), check);
    for (auto* block : llvm::drop_begin(cold))
        thunk->splice(thunk->end(), method, block->getIterator());
    for (auto& block : *thunk)
    {
        for (Instruction& inst : block)
            inst.replaceUsesOfWith(shadow, thunk->getArg(0));
    }

    llvm::IRBuilder<> builder(check);
    auto* call = builder.CreateCall(thunk, {shadow});
    call->setCallingConv(thunk->getCallingConv());
    call->setTailCallKind(llvm::CallInst::TCK_Tail);
    builder.CreateRetVoid();
    method->removeFnAttr("disable-tail-calls");
}

// Expose the exceptional edge to LLVM with callbr. The faulting instruction
// and its PC-relative table entry travel together through LLVM optimizations.
// The platform handler redirects just the instruction pointer, preserving the
// register allocation, shadow frame and EH region of the original operation.
Value* Llvm::emitFaultingInstruction(GenTree* node, Type* resultType, ArrayRef<Value*> args, StringRef instruction,
                                     StringRef constraints, CorInfoHelpFunc helper, Value* divisorForZeroCheck)
{
    llvm::BasicBlock* source = _builder.GetInsertBlock();
    llvm::BasicBlock* recovery = createInlineLlvmBlock();
    _builder.SetInsertPoint(recovery);
    if (divisorForZeroCheck != nullptr)
    {
        // x64 reports the same trap for divide by zero and MIN_VALUE / -1.
        // Only distinguish them on the exceptional edge.
        emitJumpToThrowHelper(_builder.CreateIsNull(divisorForZeroCheck), CORINFO_HELP_THROWDIVZERO DEBUGARG(node));
    }

    INDEBUG(bool tailCalled = false);
    emitHelperCall(helper, {} DEBUGARG(&tailCalled));
    _builder.CreateUnreachable();
#ifdef DEBUG
    if (tailCalled)
        SatisfyOptimizationRequirement(node, NOR_SHADOW_TAILCALL);
#endif

    llvm::BasicBlock* success = createInlineLlvmBlock();
    _builder.SetInsertPoint(source);
    auto* result = createFaultingCall(_builder, resultType, args, instruction, constraints, success, recovery,
                                      helper == CORINFO_HELP_THROWNULLREF);
    _builder.SetInsertPoint(success);
    return result;
}

bool Llvm::tryEmitFaultingLoad(GenTreeIndir* indir)
{
    bool probe = indir->OperIs(GT_NULLCHECK);
    // NAOT-LLVM: the lengths and bounds of arrays never change, so an explicit check followed by a plain
    // load lets LLVM hoist the check and the load out of loops, which the faulting form cannot.
    if (!probe && m_arrayLengthLoads.Lookup(indir))
        return false;
    if ((indir->gtFlags & GTF_IND_NONFAULTING) != 0 ||
        (!probe && (!indir->TypeIs(TYP_INT, TYP_LONG) || indir->IsUnaligned() || indir->IsVolatile())))
        return false;

    GenTree* addr = indir->Addr();
    target_size_t offset = 0;
    if (addr->isContained())
    {
        assert(addr->OperIs(GT_LEA) && addr->AsAddrMode()->HasBase() && !addr->AsAddrMode()->HasIndex());
        offset = addr->AsAddrMode()->Offset();
        addr = addr->AsAddrMode()->Base();
    }

    // Only object refs have the required null-or-valid invariant. A byref
    // could point into arbitrary memory. Keep the whole read in the null page.
    if (!addr->TypeIs(TYP_REF) || offset > 4096 - sizeof(uint64_t))
        return false;

    Value* base = consumeValue(addr, getPtrLlvmType());
    if (probe)
    {
        // A byte load leaves EFLAGS intact when LLVM schedules this probe
        // between a comparison and a conditional move or branch.
        emitFaultingInstruction(indir, Type::getInt8Ty(m_context->Context), {base}, "0: movb $1, $0",
                                "=q,*m,!i", CORINFO_HELP_THROWNULLREF);
    }
    else
    {
        // An inbounds GEP would produce poison before the null fault.
        Value* address = gepOrAddr(base, offset);
        Type* type = getLlvmTypeForVarType(indir->TypeGet());
        StringRef instruction = indir->TypeIs(TYP_LONG) ? "0: movq $1, $0" : "0: movl $1, $0";
        Value* value = emitFaultingInstruction(indir, type, {address}, instruction, "=r,*m,!i",
                                               CORINFO_HELP_THROWNULLREF);
        if (indir->OperIs(GT_IND))
        {
            annotateIndirLoad(indir, llvm::cast<Instruction>(value));
        }
        mapGenTreeToValue(indir, value);
    }
    return true;
}

// The base object of a faulting access: the pointer that is null or valid, before any constant offset.
static Value* getFaultingBase(Value* address)
{
    while (auto* gep = llvm::dyn_cast<llvm::GetElementPtrInst>(address))
    {
        if (!gep->hasAllConstantIndices())
            break;
        address = gep->getPointerOperand();
    }
    return address;
}

// Whether a "callbr" is a faulting read or probe of an object (see "tryEmitFaultingLoad"), not a division.
static bool isFaultingObjectAccess(llvm::CallBrInst* call)
{
    auto* operation = llvm::dyn_cast<llvm::InlineAsm>(call->getCalledOperand());
    if (!operation || (call->arg_size() != 1) || (call->getNumIndirectDests() != 1))
        return false;

    StringRef text = operation->getAsmString();
    return text.contains("llvmnull") && (text.starts_with("0: movl ") || text.starts_with("0: movq ") ||
                                          text.starts_with("0: movb "));
}

// An access to an object that an earlier access or a test against null has proved valid cannot fault. Making it
// a plain load, or dropping the probe, lets LLVM combine and move it like any other memory access. This is the
// case for the method table load of a cast or call after the null test of the object, and for the repeated
// probes of the same object.
static void removeRedundantFaultingAccesses(llvm::Function* function)
{
    llvm::SmallVector<llvm::CallBrInst*, 16> accesses;
    llvm::DenseMap<Value*, llvm::SmallVector<llvm::BasicBlockEdge, 2>> proofs;
    for (llvm::BasicBlock& block : *function)
    {
        Instruction* terminator = block.getTerminator();
        if (auto* call = llvm::dyn_cast<llvm::CallBrInst>(terminator))
        {
            if (isFaultingObjectAccess(call))
            {
                accesses.push_back(call);
                proofs[getFaultingBase(call->getArgOperand(0))].push_back({&block, call->getDefaultDest()});
            }
        }
        else if (auto* branch = llvm::dyn_cast<llvm::BranchInst>(terminator);
                 branch && branch->isConditional() && (branch->getSuccessor(0) != branch->getSuccessor(1)))
        {
            auto* test = llvm::dyn_cast<llvm::ICmpInst>(branch->getCondition());
            if (test && test->isEquality() && llvm::isa<llvm::ConstantPointerNull>(test->getOperand(1)))
            {
                llvm::BasicBlock* notNull = branch->getSuccessor(test->getPredicate() == llvm::ICmpInst::ICMP_EQ);
                proofs[test->getOperand(0)].push_back({&block, notNull});
            }
        }
    }

    if (accesses.empty())
        return;

    llvm::DominatorTree dominators(*function);
    llvm::SmallVector<llvm::BasicBlock*, 8> dead;
    for (llvm::CallBrInst* call : accesses)
    {
        llvm::BasicBlock* block = call->getParent();
        bool proven = false;
        for (const llvm::BasicBlockEdge& edge : proofs[getFaultingBase(call->getArgOperand(0))])
        {
            if ((edge.getStart() != block) && dominators.dominates(edge, block))
            {
                proven = true;
                break;
            }
        }

        bool isProbe = call->getType()->isIntegerTy(8);
        if (!proven || (isProbe && !call->use_empty()))
            continue;

        llvm::IRBuilder<> builder(call);
        if (!isProbe)
        {
            Type* type = call->getType();
            auto* load = builder.CreateLoad(type, call->getArgOperand(0));
            load->setAlignment(llvm::Align(type->getPrimitiveSizeInBits() / 8));
            if (auto range = call->getRetAttr(llvm::Attribute::Range); range.isValid())
            {
                const llvm::ConstantRange& bounds = range.getRange();
                load->setMetadata(llvm::LLVMContext::MD_range,
                                  llvm::MDBuilder(function->getContext()).createRange(bounds.getLower(), bounds.getUpper()));
            }
            call->replaceAllUsesWith(load);
        }
        builder.CreateBr(call->getDefaultDest());
        dead.push_back(call->getIndirectDest(0));
        call->eraseFromParent();
    }

    // The recovery blocks of the removed accesses are unreachable now, and so is whatever only they reach.
    llvm::SmallPtrSet<llvm::BasicBlock*, 8> erased;
    while (!dead.empty())
    {
        llvm::BasicBlock* block = dead.pop_back_val();
        if (erased.count(block) || !llvm::pred_empty(block) || (block == &function->getEntryBlock()))
            continue;

        llvm::SmallVector<llvm::BasicBlock*, 2> successors(llvm::successors(block));
        for (llvm::BasicBlock* successor : successors)
            successor->removePredecessor(block);
        block->dropAllReferences();
        erased.insert(block);
        block->eraseFromParent();
        dead.append(successors.begin(), successors.end());
    }
}

// Splits an address into a base and a constant byte offset, also through the native integer form of the address
// that unsafe code computes with.
static Value* splitAddressOffset(Value* address, int64_t* offset, const llvm::DataLayout& layout)
{
    *offset = 0;
    unsigned pointerBits = layout.getPointerSizeInBits();
    for (unsigned depth = 0; depth < 16; depth++)
    {
        if (auto* gep = llvm::dyn_cast<llvm::GEPOperator>(address))
        {
            llvm::APInt bytes(layout.getIndexTypeSizeInBits(gep->getType()), 0);
            if (!gep->accumulateConstantOffset(layout, bytes))
                break;
            *offset += bytes.getSExtValue();
            address = gep->getPointerOperand();
        }
        else if (llvm::isa<llvm::IntToPtrInst, llvm::PtrToIntInst>(address))
        {
            Value* source = llvm::cast<llvm::CastInst>(address)->getOperand(0);
            Type* integer = source->getType()->isPointerTy() ? address->getType() : source->getType();
            if (integer->getIntegerBitWidth() != pointerBits)
                break;
            address = source;
        }
        else if (auto* add = llvm::dyn_cast<llvm::BinaryOperator>(address);
                 add && (add->getOpcode() == llvm::Instruction::Add) && llvm::isa<llvm::ConstantInt>(add->getOperand(1)))
        {
            *offset += llvm::cast<llvm::ConstantInt>(add->getOperand(1))->getSExtValue();
            address = add->getOperand(0);
        }
        else
        {
            break;
        }
    }
    return address;
}

// The null checks of native integer addresses test for the whole null region ("address < threshold", see
// "emitNullCheckForAddress"). Unsafe code that walks a pointer through an object, like the hash of a string,
// tests it on every step. Remove the tests of addresses that are proved to stay above the null region:
//  - a valid object or byref, which a null check or a faulting access has proved, is above it, since no
//    mapping reaches into the null region;
//  - so is an address a little above one that is above it and that the code has read or written: the access
//    proves that the address is mapped, so below the reserved top of the address space, and the small step
//    cannot wrap around;
//  - so is an address that has been read or written plus an offset that cannot be negative and has a small upper
//    bound, like a 16-bit count times the element size, or a length that the code has compared with a small constant;
//  - and so is a phi of such addresses, like the pointer of a loop that starts in an object and moves up from
//    there by small steps, reading on the way;
//  - the value of a shadow frame slot just stored in the same block is the value stored;
//  - an address is above it where a check of it has passed.
// A check of a loop pointer that only its value on entry needs, such as one that starts at an address from the
// caller and then moves up from where it was checked and accessed, is done on entry only.
//
class ProvenAddressChecks
{
    // The largest step that keeps an accessed address below the end of the address space. The reserved top of
    // the address space is larger on every native target.
    static const int64_t STEP_LIMIT = 4096;
    // The largest variable offset. On 64-bit targets no address plus this offset can wrap around. On 32-bit targets
    // it could only do so for a table that extends past the end of the address space.
    static const uint64_t VARIABLE_OFFSET_LIMIT = (TARGET_POINTER_SIZE == 8) ? (1ull << 62) : (1ull << 20);

    Function* m_function;
    Value* m_shadowStack;
    const llvm::DataLayout& m_layout;
    llvm::DominatorTree m_dominators;
    // Addresses proved valid, with the blocks where they are.
    llvm::DenseMap<Value*, llvm::SmallVector<llvm::BasicBlock*, 2>> m_valid;
    // Addresses that a null region check has passed, with the blocks where they are known to be above the region.
    llvm::DenseMap<Value*, llvm::SmallVector<llvm::BasicBlock*, 2>> m_checked;
    // The accesses through each base address, at a small nonnegative offset.
    llvm::DenseMap<Value*, llvm::SmallVector<Instruction*, 4>> m_accesses;
    // The ranges of integers, from the branches on the way to a point.
    llvm::AssumptionCache m_assumptions;
    llvm::LazyValueInfo m_ranges;
    // Whether each value was proved to be above the null region. Phis under evaluation are assumed to be.
    llvm::DenseMap<Value*, bool> m_above;
    llvm::SmallVector<Value*, 16> m_aboveOrder;

    void addAccess(Value* address, Instruction* point)
    {
        int64_t offset;
        Value* base = splitAddressOffset(address, &offset, m_layout);
        if ((offset >= 0) && (offset < STEP_LIMIT))
            m_accesses[base].push_back(point);
    }

    bool isInBlocksAt(const llvm::DenseMap<Value*, llvm::SmallVector<llvm::BasicBlock*, 2>>& map, Value* address,
                      Instruction* point)
    {
        auto it = map.find(address);
        if (it == map.end())
            return false;
        for (llvm::BasicBlock* block : it->second)
        {
            if (m_dominators.dominates(block, point->getParent()))
                return true;
        }
        return false;
    }

    bool isValidAt(Value* address, Instruction* point)
    {
        return isInBlocksAt(m_valid, address, point);
    }

    // Whether a null region check of "address" has passed at "point". Unlike a valid address, a checked one need
    // not be mapped, so a step from it needs an access too.
    bool isCheckedAt(Value* address, Instruction* point)
    {
        return isInBlocksAt(m_checked, address, point);
    }

    bool isAccessedBefore(Value* base, Instruction* point)
    {
        auto it = m_accesses.find(base);
        if (it == m_accesses.end())
            return false;
        for (Instruction* access : it->second)
        {
            if ((access != point) && m_dominators.dominates(access, point))
                return true;
        }
        return false;
    }

    // Whether "value" is an address that has been accessed before "point", plus offsets that are not negative and
    // have a small sum. The access did not fault, so the address itself is above the null region.
    bool isBoundedOffsetFromAccess(Value* value, Instruction* point)
    {
        uint64_t total = 0;
        for (unsigned depth = 0; depth < 8; depth++)
        {
            int64_t offset;
            value = splitAddressOffset(value, &offset, m_layout);
            if (offset < 0)
                return false;
            total += offset;

            Value* base = nullptr;
            Value* index = nullptr;
            uint64_t scale = 1;
            if (auto* gep = llvm::dyn_cast<llvm::GetElementPtrInst>(value); gep && (gep->getNumIndices() == 1))
            {
                base = gep->getPointerOperand();
                index = gep->getOperand(1);
                scale = m_layout.getTypeAllocSize(gep->getSourceElementType()).getFixedValue();
                if (index->getType()->getIntegerBitWidth() != m_layout.getPointerSizeInBits())
                    return false;
            }
            else if (auto* add = llvm::dyn_cast<llvm::BinaryOperator>(value);
                     add && (add->getOpcode() == llvm::Instruction::Add) &&
                     (add->getType()->getIntegerBitWidth() == m_layout.getPointerSizeInBits()))
            {
                // The side that is a converted pointer is the base.
                bool swap = llvm::isa<llvm::PtrToIntInst>(add->getOperand(1));
                base = add->getOperand(swap ? 1 : 0);
                index = add->getOperand(swap ? 0 : 1);
            }

            if (base == nullptr)
                return (total < VARIABLE_OFFSET_LIMIT) && isAccessedBefore(value, point);

            llvm::APInt largest = llvm::computeKnownBits(index, m_layout).getMaxValue();
            if (largest.uge(VARIABLE_OFFSET_LIMIT / std::max<uint64_t>(scale, 1)))
                largest = m_ranges.getConstantRange(index, point, /* UndefAllowed */ false).getUnsignedMax();
            if (largest.getActiveBits() + llvm::Log2_64_Ceil(scale) > 61)
                return false;
            total += largest.getZExtValue() * scale;
            if (total >= VARIABLE_OFFSET_LIMIT)
                return false;
            value = base;
        }
        return false;
    }

    // Whether "value" is above the null region at "point", where it is used.
    bool isAboveAt(Value* value, Instruction* point)
    {
        return isValidAt(value, point) || isCheckedAt(value, point) || isAbove(value) ||
               canStepFrom(value, point, 0);
    }

    bool isAbove(Value* value)
    {
        if (auto it = m_above.find(value); it != m_above.end())
            return it->second;

        size_t mark = m_aboveOrder.size();
        m_above[value] = true;
        m_aboveOrder.push_back(value);
        bool above = computeAbove(value);
        if (!above)
        {
            // Forget what was concluded from the assumption about this value.
            while (m_aboveOrder.size() > mark)
            {
                m_above.erase(m_aboveOrder.pop_back_val());
            }
            m_above[value] = false;
        }
        return above;
    }

    // The value of "value" when control enters "block" from "pred", or null if it is not a constant.
    llvm::Constant* evaluateOnEntry(Value* value, llvm::BasicBlock* block, llvm::BasicBlock* pred, unsigned depth)
    {
        if (auto* constant = llvm::dyn_cast<llvm::Constant>(value))
            return constant;
        auto* inst = llvm::dyn_cast<Instruction>(value);
        if ((inst == nullptr) || (inst->getParent() != block) || (depth == 4))
            return nullptr;
        if (auto* phi = llvm::dyn_cast<llvm::PHINode>(inst))
            return llvm::dyn_cast<llvm::Constant>(phi->getIncomingValueForBlock(pred));
        if (!llvm::isa<llvm::BinaryOperator, llvm::ICmpInst, llvm::CastInst>(inst))
            return nullptr;

        llvm::SmallVector<llvm::Constant*, 2> operands;
        for (Value* operand : inst->operands())
        {
            llvm::Constant* constant = evaluateOnEntry(operand, block, pred, depth + 1);
            if (constant == nullptr)
                return nullptr;
            operands.push_back(constant);
        }
        return llvm::ConstantFoldInstOperands(inst, operands, m_layout);
    }

    // Whether "point" can only be reached with the values that "block" gets from other blocks than "pred". That is so
    // if a branch at the end of "block" leads to "point", but goes the other way when control comes from "pred". An
    // enumerator that has not started yet has no elements left, so its first step gets the first element.
    bool isOnlyReachedFromOthers(llvm::BasicBlock* block, llvm::BasicBlock* pred, Instruction* point)
    {
        auto* branch = llvm::dyn_cast<llvm::BranchInst>(block->getTerminator());
        if ((branch == nullptr) || !branch->isConditional() || (branch->getSuccessor(0) == branch->getSuccessor(1)))
            return false;
        auto* condition = llvm::dyn_cast_or_null<llvm::ConstantInt>(
            evaluateOnEntry(branch->getCondition(), block, pred, 0));
        if (condition == nullptr)
            return false;
        llvm::BasicBlock* other = branch->getSuccessor(condition->isOne() ? 1 : 0);
        return (other->getSinglePredecessor() == block) && m_dominators.dominates(other, point->getParent());
    }

    // Whether "base" at "point" is a valid address, or one above the null region that has been accessed. A small step
    // up from it stays above the region.
    bool canStepFrom(Value* base, Instruction* point, unsigned depth)
    {
        if (isValidAt(base, point))
            return true;
        if (isAccessedBefore(base, point) && (isCheckedAt(base, point) || isAbove(base)))
            return true;

        // The pointer of a loop has been accessed in the previous iteration.
        auto* phi = llvm::dyn_cast<llvm::PHINode>(base);
        if ((phi == nullptr) || (depth == 4))
            return false;
        bool isReached = false;
        for (unsigned i = 0; i < phi->getNumIncomingValues(); i++)
        {
            llvm::BasicBlock* pred = phi->getIncomingBlock(i);
            if (isOnlyReachedFromOthers(phi->getParent(), pred, point))
                continue;
            if (!canStepFrom(phi->getIncomingValue(i), pred->getTerminator(), depth + 1))
                return false;
            isReached = true;
        }
        return isReached;
    }

    bool computeAbove(Value* value)
    {
        auto* inst = llvm::dyn_cast<Instruction>(value);
        if ((inst == nullptr) || (inst->getFunction() != m_function))
            return false;

        if (isBoundedOffsetFromAccess(value, inst))
            return true;

        int64_t offset;
        Value* base = splitAddressOffset(value, &offset, m_layout);
        if (base != value)
        {
            if ((offset < 0) || (offset > STEP_LIMIT))
                return false;
            return ((offset == 0) && (isCheckedAt(base, inst) || isAbove(base))) || canStepFrom(base, inst, 0);
        }

        if (auto* phi = llvm::dyn_cast<llvm::PHINode>(inst))
        {
            for (unsigned i = 0; i < phi->getNumIncomingValues(); i++)
            {
                if (!isAboveAt(phi->getIncomingValue(i), phi->getIncomingBlock(i)->getTerminator()))
                    return false;
            }
            return true;
        }

        if (auto* select = llvm::dyn_cast<llvm::SelectInst>(inst))
        {
            return isAboveAt(select->getTrueValue(), select) && isAboveAt(select->getFalseValue(), select);
        }

        if (auto* load = llvm::dyn_cast<llvm::LoadInst>(inst); load && load->isSimple())
        {
            int64_t slot;
            if (splitAddressOffset(load->getPointerOperand(), &slot, m_layout) != m_shadowStack)
                return false;
            for (Instruction* prev = load->getPrevNode(); prev != nullptr; prev = prev->getPrevNode())
            {
                if (auto* store = llvm::dyn_cast<llvm::StoreInst>(prev))
                {
                    int64_t storeSlot;
                    Value* storeBase = splitAddressOffset(store->getPointerOperand(), &storeSlot, m_layout);
                    if ((storeBase == m_shadowStack) && (storeSlot == slot) && store->isSimple() &&
                        (store->getValueOperand()->getType() == load->getType()))
                    {
                        return isAboveAt(store->getValueOperand(), store);
                    }
                    if ((storeBase != m_shadowStack) || ((storeSlot < slot + TARGET_POINTER_SIZE) &&
                                                          (slot < storeSlot + TARGET_POINTER_SIZE)))
                    {
                        return false;
                    }
                }
                else if (prev->mayWriteToMemory())
                {
                    return false;
                }
            }
        }

        return false;
    }

    // A check of a phi that only some of its inputs need.
    struct PartialCheck
    {
        llvm::BranchInst* Branch;
        llvm::SmallPtrSet<llvm::BasicBlock*, 4> Proved; // The incoming blocks whose inputs are above the region.
        bool IsLoop;                                    // One of them is the source of a back edge.
    };

    // Do a check that a loop only needs on entry in a block in front of the loop, and return whether that is possible.
    // LLVM also moves it there, but not when optimizing for the smallest size.
    bool moveToLoopEntry(const PartialCheck& check)
    {
        llvm::BranchInst* branch = check.Branch;
        llvm::BasicBlock* header = branch->getParent();
        llvm::BasicBlock* fail = branch->getSuccessor(0);
        llvm::BasicBlock* passed = branch->getSuccessor(1);
        auto* test = llvm::cast<llvm::ICmpInst>(branch->getCondition());
        auto* phi = llvm::cast<llvm::PHINode>(test->getOperand(0));
        if (!check.IsLoop || (phi->getParent() != header) || (test->getParent() != header) || !fail->phis().empty() ||
            (passed->getSinglePredecessor() != header))
        {
            return false;
        }

        // The check gets ahead of the other instructions of the header, whose values the failure path cannot use then.
        for (Instruction& inst : *header)
        {
            if (inst.mayHaveSideEffects())
                return false;
            for (llvm::Use& use : inst.uses())
            {
                auto* user = llvm::cast<Instruction>(use.getUser());
                auto* userPhi = llvm::dyn_cast<llvm::PHINode>(user);
                llvm::BasicBlock* block = (userPhi != nullptr) ? userPhi->getIncomingBlock(use) : user->getParent();
                if ((block != header) && !m_dominators.dominates(passed, block))
                    return false;
            }
        }

        llvm::SmallSetVector<llvm::BasicBlock*, 4> entries;
        for (llvm::BasicBlock* incoming : phi->blocks())
        {
            if (check.Proved.contains(incoming))
                continue;
            if (!llvm::isa<llvm::BranchInst>(incoming->getTerminator()) || !entries.insert(incoming))
                return false;
        }

        llvm::BasicBlock* entry =
            llvm::BasicBlock::Create(header->getContext(), "", header->getParent(), header);
        Value* address = nullptr;
        for (llvm::PHINode& value : header->phis())
        {
            llvm::PHINode* entryValue =
                llvm::PHINode::Create(value.getType(), static_cast<unsigned>(entries.size()), "", entry);
            for (llvm::BasicBlock* incoming : entries)
            {
                entryValue->addIncoming(value.getIncomingValueForBlock(incoming), incoming);
                value.removeIncomingValue(incoming, /* DeletePHIIfEmpty */ false);
            }
            value.addIncoming(entryValue, entry);
            if (&value == phi)
                address = entryValue;
        }
        for (llvm::BasicBlock* incoming : entries)
        {
            incoming->getTerminator()->replaceSuccessorWith(header, entry);
        }

        auto* entryTest = new llvm::ICmpInst(entry, test->getPredicate(), address, test->getOperand(1));
        auto* entryBranch = llvm::BranchInst::Create(fail, header, entryTest, entry);
        entryBranch->copyMetadata(*branch, {llvm::LLVMContext::MD_prof, llvm::LLVMContext::MD_dbg});
        llvm::BranchInst::Create(passed, branch->getIterator())->setDebugLoc(branch->getDebugLoc());
        branch->eraseFromParent();
        if (test->use_empty())
        {
            test->eraseFromParent();
        }
        return true;
    }

public:
    ProvenAddressChecks(Function* function, Value* shadowStack)
        : m_function(function), m_shadowStack(shadowStack), m_layout(function->getDataLayout()),
          m_dominators(*function), m_assumptions(*function), m_ranges(&m_assumptions, &m_layout)
    {
        for (llvm::BasicBlock& block : *function)
        {
            // The null checks of addresses that are null or valid (see "emitNullCheckForAddress").
            auto* branch = llvm::dyn_cast<llvm::BranchInst>(block.getTerminator());
            auto* test = (branch != nullptr) && branch->isConditional()
                             ? llvm::dyn_cast<llvm::ICmpInst>(branch->getCondition())
                             : nullptr;
            if ((test != nullptr) && (test->getMetadata("naot.valid") != nullptr) &&
                (test->getPredicate() == llvm::ICmpInst::ICMP_EQ) &&
                (branch->getSuccessor(1)->getSinglePredecessor() == &block))
            {
                m_valid[test->getOperand(0)].push_back(branch->getSuccessor(1));
            }

            for (Instruction& inst : block)
            {
                if (auto* load = llvm::dyn_cast<llvm::LoadInst>(&inst))
                {
                    addAccess(load->getPointerOperand(), load);
                }
                else if (auto* store = llvm::dyn_cast<llvm::StoreInst>(&inst))
                {
                    addAccess(store->getPointerOperand(), store);
                }
                else if (auto* access = llvm::dyn_cast<llvm::CallBrInst>(&inst); access && isFaultingObjectAccess(access))
                {
                    // The access is done once its normal destination is reached, and the object it reads is valid.
                    llvm::BasicBlock* done = access->getDefaultDest();
                    if (done->getSinglePredecessor() == &block)
                    {
                        addAccess(access->getArgOperand(0), &*done->getFirstInsertionPt());
                        m_valid[getFaultingBase(access->getArgOperand(0))].push_back(done);
                    }
                }
            }
        }
    }

    // Returns whether any check was removed. With "loopEntry", a check that passes also proves its address above
    // the region where the check dominates, and a check of a phi that only some of its inputs need, such as the
    // pointer of a loop that starts at an address from the caller, is done on the edges of those inputs only.
    bool Remove(uint64_t threshold, bool loopEntry)
    {
        using namespace llvm::PatternMatch;
        auto getCheck = [threshold](llvm::BasicBlock& block) -> llvm::ICmpInst* {
            auto* branch = llvm::dyn_cast<llvm::BranchInst>(block.getTerminator());
            auto* test = (branch != nullptr) && branch->isConditional()
                             ? llvm::dyn_cast<llvm::ICmpInst>(branch->getCondition())
                             : nullptr;
            if ((test != nullptr) && (test->getPredicate() == llvm::ICmpInst::ICMP_ULT) &&
                match(test->getOperand(1), m_IntToPtr(m_SpecificInt(threshold))))
            {
                return test;
            }
            return nullptr;
        };

        if (loopEntry)
        {
            for (llvm::BasicBlock& block : *m_function)
            {
                llvm::ICmpInst* test = getCheck(block);
                llvm::BasicBlock* passed = (test != nullptr) ? block.getTerminator()->getSuccessor(1) : nullptr;
                if ((passed != nullptr) && (passed->getSinglePredecessor() == &block))
                {
                    m_checked[test->getOperand(0)].push_back(passed);
                }
            }
        }

        llvm::SmallVector<llvm::BranchInst*, 4> removable;
        llvm::SmallVector<PartialCheck, 4> partial;
        for (llvm::BasicBlock& block : *m_function)
        {
            llvm::ICmpInst* test = getCheck(block);
            if (test == nullptr)
                continue;

            auto* branch = llvm::cast<llvm::BranchInst>(block.getTerminator());
            if (isAboveAt(test->getOperand(0), branch) || isBoundedOffsetFromAccess(test->getOperand(0), branch))
            {
                removable.push_back(branch);
            }
            else if (auto* phi = llvm::dyn_cast<llvm::PHINode>(test->getOperand(0)); loopEntry && (phi != nullptr))
            {
                PartialCheck check{branch, {}, false};
                for (unsigned i = 0; i < phi->getNumIncomingValues(); i++)
                {
                    llvm::BasicBlock* incoming = phi->getIncomingBlock(i);
                    if (isAboveAt(phi->getIncomingValue(i), incoming->getTerminator()))
                    {
                        check.Proved.insert(incoming);
                        check.IsLoop |= m_dominators.dominates(&block, incoming);
                    }
                }
                if (!check.Proved.empty())
                {
                    partial.push_back(check);
                }
            }
        }

        // "address < threshold" on a phi is the phi of the same test of its inputs, which is false for the inputs
        // that are above the region. Jump threading then skips the check on their edges, like the back edge of a loop
        // whose pointer only moves up from where it was checked and accessed.
        for (const PartialCheck& check : partial)
        {
            if (moveToLoopEntry(check))
                continue;

            llvm::BranchInst* branch = check.Branch;
            auto* test = llvm::cast<llvm::ICmpInst>(branch->getCondition());
            auto* phi = llvm::cast<llvm::PHINode>(test->getOperand(0));
            llvm::PHINode* tests = llvm::PHINode::Create(test->getType(), phi->getNumIncomingValues(), "",
                                                         phi->getParent()->getFirstNonPHIIt());
            llvm::DenseMap<llvm::BasicBlock*, Value*> edgeTests;
            for (unsigned i = 0; i < phi->getNumIncomingValues(); i++)
            {
                llvm::BasicBlock* incoming = phi->getIncomingBlock(i);
                Value*& edgeTest = edgeTests[incoming];
                if (edgeTest == nullptr)
                {
                    Value* address = phi->getIncomingValue(i);
                    if (check.Proved.contains(incoming))
                    {
                        edgeTest = llvm::ConstantInt::getFalse(test->getContext());
                    }
                    else
                    {
                        edgeTest = new llvm::ICmpInst(incoming->getTerminator()->getIterator(), test->getPredicate(),
                                                      address, test->getOperand(1));
                    }
                }
                tests->addIncoming(edgeTest, incoming);
            }
            branch->setCondition(tests);
            if (test->use_empty())
            {
                test->eraseFromParent();
            }
        }

        for (llvm::BranchInst* branch : removable)
        {
            llvm::BasicBlock* block = branch->getParent();
            llvm::BasicBlock* fail = branch->getSuccessor(0);
            llvm::BranchInst::Create(branch->getSuccessor(1), branch->getIterator());
            fail->removePredecessor(block);
            branch->eraseFromParent();
            if (llvm::pred_empty(fail))
            {
                llvm::DeleteDeadBlock(fail);
            }
        }
        return !removable.empty() || !partial.empty();
    }
};
