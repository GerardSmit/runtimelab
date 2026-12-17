// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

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

    // See Runtime/Llvm/FaultMap.inl. Keep read faults and division traps
    // separate. Each record contains two self-relative 32-bit displacements.
    bool load = helper == CORINFO_HELP_THROWNULLREF;
    std::string text = instruction.str();
    text += "\n.pushsection ";
    text += load ? "llvmnull" : "llvmdiv";
    text += m_context->Module.getTargetTriple().isOSWindows() ? "$$M,\"dr\"" : ",\"aR\",@progbits";
    text += "\n.balign 8\n.long 0b - .\n.long ";
    text += load ? "${2:l}" : "${4:l}";
    text += " - .\n.popsection";

    Type* argTypes[2];
    assert(args.size() <= ArrLen(argTypes));
    for (unsigned i = 0; i < args.size(); i++)
        argTypes[i] = args[i]->getType();
    FunctionType* type = FunctionType::get(resultType, ArrayRef<Type*>(argTypes, args.size()), false);
    llvm::InlineAsm* operation = llvm::InlineAsm::get(type, text, constraints, /* hasSideEffects */ true);
    llvm::BasicBlock* success = createInlineLlvmBlock();
    _builder.SetInsertPoint(source);
    llvm::CallBrInst* result = _builder.CreateCallBr(type, operation, success, {recovery}, args);

    // Describe the memory the instruction reads instead of clobbering all memory, so that other loads and
    // stores can still be combined and moved across the check. A load reads only through its address
    // argument and a division reads no memory. The side effect keeps the machine scheduler from moving
    // memory accesses across the instruction, which has no memory operand at that level.
    result->setMemoryEffects(load ? llvm::MemoryEffects::argMemOnly(llvm::ModRefInfo::Ref)
                                  : llvm::MemoryEffects::none());
    result->setDoesNotThrow();
    _builder.SetInsertPoint(success);
    return result;
}

bool Llvm::tryEmitFaultingLoad(GenTreeIndir* indir)
{
    bool probe = indir->OperIs(GT_NULLCHECK);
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
        mapGenTreeToValue(indir, value);
    }
    return true;
}
