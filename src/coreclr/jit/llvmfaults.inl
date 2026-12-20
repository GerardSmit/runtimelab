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
    Value* value = createFaultingCall(builder, vector, {address}, avx ? "0: vmovdqu ($1), $0" : "0: movdqu ($1), $0",
                                     "=x,r,!i", success, recovery, true);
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
    // invariant load lets LLVM hoist the check and the load out of loops, which the faulting form cannot.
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
        emitFaultingInstruction(indir, Type::getInt8Ty(m_context->Context), {base}, "0: movb ($1), $0",
                                "=q,r,!i", CORINFO_HELP_THROWNULLREF);
    }
    else
    {
        // An inbounds GEP would produce poison before the null fault.
        Value* address = gepOrAddr(base, offset);
        Type* type = getLlvmTypeForVarType(indir->TypeGet());
        StringRef instruction = indir->TypeIs(TYP_LONG) ? "0: movq ($1), $0" : "0: movl ($1), $0";
        Value* value = emitFaultingInstruction(indir, type, {address}, instruction, "=r,r,!i",
                                               CORINFO_HELP_THROWNULLREF);
        if (indir->OperIs(GT_IND))
        {
            annotateIndirLoad(indir, llvm::cast<Instruction>(value));
        }
        mapGenTreeToValue(indir, value);
    }
    return true;
}
