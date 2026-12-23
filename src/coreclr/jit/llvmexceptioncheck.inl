// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// With emulated exception handling, every call that may throw is followed by a load of the thread's exception flag
// and a branch to the handler, or to a block that returns zero.

// Whether an instruction can run after a call that threw, and whose return value then means nothing.
static bool isHarmlessAfterThrow(Instruction& inst)
{
    return llvm::isa<llvm::PHINode>(inst) ||
           (!inst.mayReadOrWriteMemory() && llvm::isSafeToSpeculativelyExecute(&inst));
}

// Whether a block only computes a return value and returns it, possibly through one more block.
static bool onlyReturns(llvm::BasicBlock* block)
{
    for (int depth = 0; depth < 2; depth++)
    {
        for (Instruction& inst : *block)
        {
            if (!inst.isTerminator() && !isHarmlessAfterThrow(inst))
                return false;
        }
        Instruction* terminator = block->getTerminator();
        if (llvm::isa<llvm::ReturnInst>(terminator))
            return true;
        auto* jump = llvm::dyn_cast<llvm::BranchInst>(terminator);
        if ((jump == nullptr) || jump->isConditional())
            return false;
        block = jump->getSuccessor(0);
    }
    return false;
}

// A call that is the last thing a method does needs no check: the method returns to its caller either way, and the
// caller makes the same check before it looks at the return value.
static void removeTailExceptionChecks(Value* flagAddress, llvm::BasicBlock* returnBlock)
{
    llvm::SmallVector<llvm::BranchInst*, 8> checks;
    for (llvm::BasicBlock* block : llvm::predecessors(returnBlock))
    {
        auto* branch = llvm::dyn_cast<llvm::BranchInst>(block->getTerminator());
        if ((branch != nullptr) && branch->isConditional() && (branch->getSuccessor(0) == returnBlock) &&
            (branch->getSuccessor(1) != returnBlock) && onlyReturns(branch->getSuccessor(1)))
        {
            checks.push_back(branch);
        }
    }

    for (llvm::BranchInst* branch : checks)
    {
        auto* test = llvm::dyn_cast<llvm::ICmpInst>(branch->getCondition());
        auto* flag = (test != nullptr) ? llvm::dyn_cast<llvm::LoadInst>(test->getOperand(0)) : nullptr;
        if ((flag == nullptr) || (flag->getPointerOperand() != flagAddress) || !flag->hasOneUse() || !test->hasOneUse())
            continue;

        returnBlock->removePredecessor(branch->getParent());
        llvm::BranchInst::Create(branch->getSuccessor(1), branch->getIterator());
        branch->eraseFromParent();
        test->eraseFromParent();
        flag->eraseFromParent();
    }
}

// The address of the flag is computed once, in the entry block, so that a loop with calls does not repeat it. Move it
// down to the paths that make calls, but not into a loop: a method that returns early then skips the lookup of the
// thread local storage, and needs no register for the address.
static void sinkExceptionFlagAddress(Function* function, Instruction* address)
{
    if (address->use_empty())
    {
        address->eraseFromParent();
        return;
    }

    llvm::DominatorTree dominators(*function);
    llvm::BasicBlock* target = nullptr;
    for (llvm::Use& use : address->uses())
    {
        auto* user = llvm::cast<Instruction>(use.getUser());
        auto* phi = llvm::dyn_cast<llvm::PHINode>(user);
        llvm::BasicBlock* block = (phi != nullptr) ? phi->getIncomingBlock(use) : user->getParent();
        if (!dominators.isReachableFromEntry(block))
            continue;
        target = (target == nullptr) ? block : dominators.findNearestCommonDominator(target, block);
    }

    while ((target != nullptr) && (target != address->getParent()) && isInCycle(target))
    {
        target = dominators.getNode(target)->getIDom()->getBlock();
    }

    if ((target != nullptr) && (target != address->getParent()))
    {
        address->moveBefore(*target, target->getFirstInsertionPt());
    }
}
