// ================================================================================================================
// |                                       Lowering for the LLVM backend                                          |
// ================================================================================================================

#include "llvm.h"

void Llvm::AddUnhandledExceptionHandler()
{
    if (!_compiler->opts.IsReversePInvoke())
    {
        return;
    }

    BasicBlock* firstTryBlock = _compiler->fgFirstBB;

    // TODO-LLVM-CQ: Optimize for empty blocks.

    // Maintain the "init BB" invariant, insert a new block before the first block that is outside the region.
    _compiler->fgCreateNewInitBB();

    BasicBlock* lastTryBlock = _compiler->fgLastBB;

    // Create a block for the filter and filter handler. The handler part is unreachable, but
    // we need it for the EH table to be well-formed.
    BasicBlock* filterBlock = _compiler->fgNewBBafter(BBJ_THROW, lastTryBlock, false);
    BasicBlock* handlerBlock = _compiler->fgNewBBafter(BBJ_THROW, filterBlock, false);

    // Add the new EH region at the end, since it is the least nested, and thus should be last.
    unsigned newEhIndex = _compiler->compHndBBtabCount;
    EHblkDsc* newEhDsc = _compiler->fgTryAddEHTableEntries(newEhIndex);
    assert(newEhDsc != nullptr);

    // Initialize the new entry.
    newEhDsc->ebdHandlerType = EH_HANDLER_FILTER;
    newEhDsc->ebdTryBeg = firstTryBlock;
    newEhDsc->ebdTryLast = lastTryBlock;
    newEhDsc->ebdFilter = filterBlock;
    newEhDsc->ebdHndBeg = handlerBlock;
    newEhDsc->ebdHndLast = handlerBlock;

    newEhDsc->ebdEnclosingTryIndex = EHblkDsc::NO_ENCLOSING_INDEX;
    newEhDsc->ebdEnclosingHndIndex = EHblkDsc::NO_ENCLOSING_INDEX;

    newEhDsc->ebdTryBegOffset = firstTryBlock->bbCodeOffs;
    newEhDsc->ebdTryEndOffset = lastTryBlock->bbCodeOffsEnd;
    newEhDsc->ebdFilterBegOffset = 0; // Filter doesn't correspond to any IL.
    newEhDsc->ebdHndBegOffset = 0; // Handler doesn't correspond to any IL.
    newEhDsc->ebdHndEndOffset = 0; // Handler doesn't correspond to any IL.
    newEhDsc->ebdID = _compiler->compEHID++;

    // Set some flags on the new region. This is the same as when we set up
    // EH regions in fgFindBasicBlocks(). Note that the try has no enclosing
    // handler, and the filter with filter handler have no enclosing try.
    firstTryBlock->SetFlags(BBF_DONT_REMOVE | BBF_IMPORTED);
    firstTryBlock->setTryIndex(newEhIndex);
    firstTryBlock->clearHndIndex();

    filterBlock->SetFlags(BBF_DONT_REMOVE | BBF_IMPORTED);
    filterBlock->SetCatchType(BBCT_FILTER);
    filterBlock->clearTryIndex();
    filterBlock->setHndIndex(newEhIndex);
    filterBlock->bbRefs = 1; // Artificial ref count to satisfy assert in fgRemoveEmptyTryCatchOrTryFault.

    handlerBlock->SetFlags(BBF_DONT_REMOVE | BBF_IMPORTED);
    handlerBlock->SetCatchType(BBCT_FILTER_HANDLER);
    handlerBlock->clearTryIndex();
    handlerBlock->setHndIndex(newEhIndex);
    handlerBlock->bbRefs = 1; // Artificial ref count to satisfy assert in fgRemoveEmptyTryCatchOrTryFault.

    // Walk the user code blocks and set all blocks that don't already have a try handler
    // to point to the new try handler.
    for (BasicBlock* block : _compiler->Blocks(firstTryBlock, lastTryBlock))
    {
        if (!block->hasTryIndex())
        {
            block->setTryIndex(newEhIndex);
        }
    }

    // Walk the EH table. Make every EH entry that doesn't already have an enclosing try
    // index mark this new entry as their enclosing try index.
    for (unsigned ehIndex = 0; ehIndex < newEhIndex; ehIndex++)
    {
        EHblkDsc* ehDsc = _compiler->ehGetDsc(ehIndex);
        if (ehDsc->ebdEnclosingTryIndex == EHblkDsc::NO_ENCLOSING_INDEX)
        {
            // This EH region wasn't previously nested, but now it is.
            ehDsc->ebdEnclosingTryIndex = static_cast<unsigned short>(newEhIndex);
        }
    }

    GenTree* catchArg = new (_compiler, GT_CATCH_ARG) GenTree(GT_CATCH_ARG, TYP_REF);
    catchArg->gtFlags |= GTF_ORDER_SIDEEFF;

    GenTree* handlerCall = _compiler->gtNewHelperCallNode(CORINFO_HELP_LLVM_EH_UNHANDLED_EXCEPTION, TYP_VOID, catchArg);
    Statement* handlerStmt = _compiler->gtNewStmt(handlerCall);
    _compiler->fgInsertStmtAtEnd(filterBlock, handlerStmt);

#ifdef DEBUG
    if (_compiler->verbose)
    {
        printf("ReversePInvoke method - created additional EH descriptor EH#%u for the unhandled exception filter\n",
               newEhIndex);
        _compiler->fgDispBasicBlocks();
        _compiler->fgDispHandlerTab();
    }

    _compiler->fgVerifyHandlerTab();
#endif // DEBUG
}

//------------------------------------------------------------------------
// NeedsSingleEntryTryRegions: Must all try regions be entered via their first block?
//
// The resumption of a runtime async method transfers control into the middle of
// the try regions enclosing the suspension point. Native WASM exception handling
// pads cannot be entered this way: a protected region inside a loop makes its
// pad part of that loop, the resumption's rethrow of the callee's exception
// unwinds to it from the outside, and LLVM does not fix up irreducible control
// flow where the second entry into a loop is an unwind edge. The other models
// catch using ordinary control flow and so do not have this problem.
//
// Return Value:
//    Whether "fgWasmRepairTryEntries" needs to be run on this method.
//
bool Llvm::NeedsSingleEntryTryRegions() const
{
    return (m_ehModel == CORINFO_LLVM_EH_WASM) && (_compiler->compHndBBtabCount != 0);
}

//------------------------------------------------------------------------
// MarkLoopsForGcPolls: Mark the blocks in which loops poll for a GC.
//
// Threads running managed code cannot be hijacked for a GC suspension, so
// with threads ("JitGcPollLoops") every loop polls for it once per iteration,
// unless "getLoopGcPoll" finds that the loop needs fewer polls.
// The back edges are the DFS retreating edges; "fgInsertGCPolls" then inserts
// the polls into the marked blocks.
//
// Every cycle of normal flow contains at least one retreating edge, since the
// DFS walks all successors. A retreating edge can leave any block kind with
// normal successors, so each one gets a poll on a block "fgInsertGCPolls"
// accepts that is passed on every trip around the cycle:
//
//  - BBJ_ALWAYS, BBJ_COND, BBJ_SWITCH: the block itself.
//  - BBJ_CALLFINALLY: the target of the edge (see "pollCallFinally").
//  - BBJ_CALLFINALLYRET: likewise for the paired BBJ_CALLFINALLY, which always
//    runs just before it; the pair tail itself must stay empty. This is the back edge of
//    "while (c) { try { } finally { } }" and of a "lock" or "using" at the end
//    of a loop body when the finally is not cloned (always so in MinOpts).
//  - BBJ_EHCATCHRET: the continuation, when it can hold a poll.
//
// A BBJ_EHFINALLYRET edge targets a pair tail, whose only predecessor is the
// finally return, so it is never retreating. Cycles through a BBJ_EHFILTERRET
// edge, or through a catch whose continuation cannot hold a poll, need an
// exception thrown on every trip, and a throw calls into the runtime.
//
void Llvm::MarkLoopsForGcPolls()
{
    if (JitConfig.JitGcPollLoops() == 0)
    {
        return;
    }

    auto canHoldPoll = [](BasicBlock* block) {
        return block->KindIs(BBJ_ALWAYS, BBJ_COND, BBJ_SWITCH, BBJ_CALLFINALLY, BBJ_RETURN, BBJ_THROW);
    };

    auto markForPoll = [this](BasicBlock* block) {
        JITDUMP("Marking " FMT_BB " for a loop GC poll\n", block->bbNum);
        block->SetFlags(BBF_NEEDS_GCPOLL);
        _compiler->optMethodFlags |= OMF_NEEDS_GCPOLLS;
    };

    // An inline poll splits its block in two, and the first half branches to the second. A BBJ_CALLFINALLY is
    // outside the try region of its finally, which must be where all branches to it come from, so it cannot
    // hold an inline poll. Its cycle also passes through the target of the back edge, so poll there instead,
    // or call the poll helper in the BBJ_CALLFINALLY itself, which does not split it.
    auto pollCallFinally = [&](BasicBlock* callFinally, BasicBlock* target) {
        assert(callFinally->KindIs(BBJ_CALLFINALLY));
        if (_compiler->opts.OptimizationDisabled())
        {
            // Polls in MinOpts are calls.
            markForPoll(callFinally);
        }
        else if (canHoldPoll(target) && !target->KindIs(BBJ_CALLFINALLY))
        {
            markForPoll(target);
        }
        else
        {
            JITDUMP("Calling the GC poll helper in " FMT_BB "\n", callFinally->bbNum);
            _compiler->fgCreateGCPoll(Compiler::GCPOLL_CALL, callFinally);
        }
    };

    FlowGraphDfsTree*      dfsTree = _compiler->fgComputeDfs();
    if (dfsTree->HasCycle() &&
        (strcmp(GetMangledMethodName(m_info->compMethodHnd),
                GetMangledSymbolName(getSymbolHandleForHelperFunc(CORINFO_HELP_ISINSTANCEOFCLASS))) == 0))
    {
        // "annotateHelperCallSite" tells LLVM that this helper only reads memory, so no collection may run in it. Its
        // loop goes over the base types of a class, which are few.
        JITDUMP("Not polling in the loops of a helper that only reads memory\n");
        return;
    }

    FlowGraphNaturalLoops* loops     = nullptr;
    LoopGcPoll*            loopPolls = nullptr; // By the index of the loop.
    if (_compiler->opts.OptimizationEnabled() && dfsTree->HasCycle())
    {
        loops = FlowGraphNaturalLoops::Find(dfsTree);
    }

    // The cycles of a method can all be irreducible, which are not natural loops.
    if ((loops != nullptr) && (loops->NumLoops() != 0))
    {
        FlowGraphDominatorTree* domTree = FlowGraphDominatorTree::Build(dfsTree);
        loopPolls                       = new (_compiler, CMK_Codegen) LoopGcPoll[loops->NumLoops()];
        for (unsigned i = static_cast<unsigned>(loops->NumLoops()); i-- > 0;) // The inner loops first.
        {
            loopPolls[i] = getLoopGcPoll(loops->GetLoopByIndex(i), domTree, loopPolls);
            for (unsigned j = 0; j < loopPolls[i].BlockCount; j++)
            {
                markForPoll(loopPolls[i].Blocks[j]);
            }
        }
    }

    struct ZeroStepPoll
    {
        BasicBlock* Block;
        unsigned    StepLclNum;
    };
    ArrayStack<ZeroStepPoll> zeroStepPolls(_compiler->getAllocator(CMK_Codegen));

    for (BasicBlock* const block : _compiler->Blocks())
    {
        if (!dfsTree->Contains(block))
        {
            continue;
        }

        unsigned zeroStepLclNum = BAD_VAR_NUM;
        for (BasicBlock* const succ : block->Succs())
        {
            if (!dfsTree->Contains(succ) || !dfsTree->IsAncestor(succ, block))
            {
                continue;
            }

            FlowGraphNaturalLoop* loop = (loops != nullptr) ? loops->GetLoopByHeader(succ) : nullptr;
            if (loop != nullptr)
            {
                LoopGcPoll poll = loopPolls[loop->GetIndex()];
                if ((poll.Kind == LoopGcPoll::None) || (poll.Kind == LoopGcPoll::SlowBlocks))
                {
                    JITDUMP("Not polling on the back edge " FMT_BB " -> " FMT_BB " of a bounded loop\n", block->bbNum,
                            succ->bbNum);
                    continue;
                }
                if ((poll.Kind == LoopGcPoll::ZeroStep) && block->KindIs(BBJ_ALWAYS, BBJ_COND) &&
                    (zeroStepLclNum == BAD_VAR_NUM))
                {
                    zeroStepLclNum = poll.StepLclNum;
                    continue;
                }
            }

            // This poll does not depend on a step, so it covers the other back edges of the block too.
            zeroStepLclNum = BAD_VAR_NUM;
            if (block->KindIs(BBJ_ALWAYS, BBJ_COND, BBJ_SWITCH))
            {
                markForPoll(block);
            }
            else if (block->KindIs(BBJ_CALLFINALLY))
            {
                pollCallFinally(block, succ);
            }
            else if (block->isBBCallFinallyPairTail())
            {
                pollCallFinally(block->Prev(), succ);
            }
            else if (block->KindIs(BBJ_EHCATCHRET) && canHoldPoll(succ))
            {
                markForPoll(succ);
            }
            else
            {
                JITDUMP("Not polling on the retreating edge " FMT_BB " -> " FMT_BB "\n", block->bbNum, succ->bbNum);
            }
            break;
        }

        if (zeroStepLclNum != BAD_VAR_NUM)
        {
            zeroStepPolls.Push({block, zeroStepLclNum});
        }
    }

    // These polls add blocks, so they have to wait until the walk over the blocks is done.
    for (int i = 0; i < zeroStepPolls.Height(); i++)
    {
        ZeroStepPoll poll = zeroStepPolls.Bottom(i);
        if (!poll.Block->HasFlag(BBF_NEEDS_GCPOLL))
        {
            markForPoll(addZeroStepBlock(poll.Block, poll.StepLclNum));
        }
    }
}

//------------------------------------------------------------------------
// addZeroStepBlock: Add a block that only runs when the step of a loop is zero.
//
// Arguments:
//    block      - A block of the loop that ends in a jump or in a condition
//    stepLclNum - The local that has the step as its value
//
// Return Value:
//    The new block, which is empty. It runs after the statements of "block"
//    and before its terminator, which moves to another new block.
//
// Notes:
//    LLVM removes the test, and a poll in the new block with it, where it can
//    prove that the step is not zero.
//
BasicBlock* Llvm::addZeroStepBlock(BasicBlock* block, unsigned stepLclNum)
{
    assert(block->KindIs(BBJ_ALWAYS, BBJ_COND));

    // This is the same control flow as that of an inline poll, see "fgCreateGCPoll".
    BasicBlock* bottom = _compiler->fgSplitBlockAtEnd(block);
    if (bottom->KindIs(BBJ_COND))
    {
        Statement* conditionStmt = block->lastStmt();
        _compiler->fgUnlinkStmt(block, conditionStmt);
        _compiler->fgInsertStmtAtEnd(bottom, conditionStmt);
    }

    BasicBlock* zeroBlock = _compiler->fgNewBBafter(BBJ_ALWAYS, block, /* extendRegion */ true);
    zeroBlock->CopyFlags(block, BBF_IMPORTED);
    zeroBlock->bbSetRunRarely();

    GenTree* relop = _compiler->gtNewOperNode(GT_NE, TYP_INT, _compiler->gtNewLclvNode(stepLclNum, TYP_INT),
                                              _compiler->gtNewIconNode(0));
    relop->gtFlags |= GTF_RELOP_JMP_USED | GTF_DONT_CSE;
    GenTree* jtrue = _compiler->gtNewOperNode(GT_JTRUE, TYP_VOID, relop);
    _compiler->gtSetEvalOrder(jtrue);
    Statement* stmt = _compiler->fgNewStmtAtEnd(block, jtrue);
    if (_compiler->fgNodeThreading != NodeThreading::None)
    {
        _compiler->gtSetStmtInfo(stmt);
        _compiler->fgSetStmtSeq(stmt);
    }

    FlowEdge* trueEdge  = block->GetTargetEdge();
    FlowEdge* falseEdge = _compiler->fgAddRefPred(zeroBlock, block);
    trueEdge->setLikelihood(1.0);
    falseEdge->setLikelihood(0.0);
    block->SetCond(trueEdge, falseEdge);
    zeroBlock->SetTargetEdge(_compiler->fgAddRefPred(bottom, zeroBlock));

    JITDUMP("Added " FMT_BB " at the end of " FMT_BB " for when the step V%02u is zero\n", zeroBlock->bbNum,
            block->bbNum, stepLclNum);
    return zeroBlock;
}

//------------------------------------------------------------------------
// collectLinearAddressLocals: Collect the locals that an address changes with in a linear way.
//
// Arguments:
//    address - The address of an indirection
//    locals  - Where to add the local numbers
//
// Notes:
//    A local that steps by a constant moves a "base + local * scale" address by a constant too, but not
//    "base + (local & mask)", which can stay in the same place.
//
static void collectLinearAddressLocals(GenTree* address, ArrayStack<unsigned>* locals)
{
    if (address->OperIs(GT_LCL_VAR))
    {
        locals->Push(address->AsLclVar()->GetLclNum());
    }
    else if (address->OperIs(GT_ADD, GT_SUB) && !address->gtOverflow())
    {
        collectLinearAddressLocals(address->gtGetOp1(), locals);
        collectLinearAddressLocals(address->gtGetOp2(), locals);
    }
    else if (address->OperIs(GT_MUL, GT_LSH) && !address->gtOverflowEx() && address->gtGetOp2()->IsIntegralConst())
    {
        collectLinearAddressLocals(address->gtGetOp1(), locals);
    }
    else if (address->OperIs(GT_CAST) && !address->gtOverflow())
    {
        collectLinearAddressLocals(address->gtGetOp1(), locals);
    }
}

//------------------------------------------------------------------------
// getLoopGcPoll: Find where a loop has to poll for a GC.
//
// Arguments:
//    loop       - The loop
//    domTree    - The dominator tree of the flow graph
//    innerPolls - The results for the loops inside this one, by index
//
// Return Value:
//    Nowhere for a bounded loop without calls: it ends by itself, soon enough
//    for a GC to wait for it. A bounded loop that makes calls or has an inner
//    loop on only some of its paths polls in the blocks that lead to them.
//    Every other loop polls on its back edges. If only a step of zero keeps it
//    from being bounded, it does so only when the local with the step is zero.
//
// Notes:
//    A poll on every iteration costs a load and a branch, and it keeps LLVM
//    from unrolling, rotating or vectorizing the loop. A GC waits for a
//    bounded loop to end: the poll on the back edge of the loop around it, or
//    on the return to a caller, follows. One kind of bounded loop moves
//    through memory, so it ends at the latest where the address space does.
//    The others end after at most 2^32 iterations of their body, or a few
//    times as many if their counter goes through copies.
//
//    Every iteration of the latter steps an "int" counter towards an exit
//    test, or towards a bounds check, whose exception leaves the loop. The
//    counter must reach the end of the range that the loop continues on:
//     - A step of one reaches it for "<", ">" and "!=", wrapping around or
//       not. "<=" against "int.MaxValue" would never end. The JIT counts
//       loops down towards zero, so its own "--i != 0" form qualifies.
//     - A larger step reaches it for "<", "<=", ">" and ">=" when it moves
//       towards the limit and cannot wrap around first, which follows from
//       the largest (or smallest) value the limit can have.
//     - Every step but zero reaches it for a range test, which continues
//       from zero up to a limit that is never negative: an unsigned "<" or
//       "<=", or the bounds check of an array.
//       As unsigned numbers, the values from 2^31 to 2^32-1 are outside
//       of the range for every limit, and no step is large enough to jump
//       over them. So the step can be the value of a local that the loop does
//       not change. Only if that is zero, the loop can run forever.
//
//    Except in a range test, the limit has to be invariant: nothing in the
//    loop writes it. A limit read from memory, such as the size of a
//    "List<T>", is invariant in a loop that does not store to memory, which a
//    call can do too. Another thread can still change it, but that thread
//    polls too, and the loop ends once the GC stops it.
//
//    A callee can run a bounded loop of its own, so waiting for a loop with
//    calls to end can take too long. The same goes for an inner loop. But only
//    the iterations that get to one of these slow blocks have to poll. If some
//    iterations avoid a slow block, a block that dominates it does not run on
//    every iteration either, and the poll goes there instead of on the back
//    edges.
//
//    The rest of the loop then only has to be bounded between two of these
//    polls, so what the slow parts do to the counter and to the limit does not
//    matter, and the exit test can lead to a slow part instead of out of the
//    loop. This is the loop over the rows of a table that is stored in chunks:
//    the enumerator counts the rows of a chunk, and goes to the next chunk in
//    an inner loop.
//
//    Only such a loop polls in front of its inner loop. In other loops, most
//    iterations get to the inner loop, which is only skipped if it has nothing
//    to do. A poll between that test and the inner loop keeps LLVM from using
//    the test to remove bounds checks, so the poll stays on the back edges.
//
//    The calls of the helpers that run static constructors do not count: such
//    a helper runs the constructor once, and then returns at once. The access
//    to a static field of a type with a constructor checks for it on every
//    iteration of a loop.
//
Llvm::LoopGcPoll Llvm::getLoopGcPoll(FlowGraphNaturalLoop*   loop,
                                     FlowGraphDominatorTree* domTree,
                                     const LoopGcPoll*       innerPolls)
{
    const LoopGcPoll pollBackEdges{LoopGcPoll::BackEdges, BAD_VAR_NUM, 0, {}};

    // A block that runs on every iteration dominates the sources of all back edges.
    auto runsOnEveryIteration = [loop, domTree](BasicBlock* block) {
        for (FlowEdge* backEdge : loop->BackEdges())
        {
            if (!domTree->Dominates(block, backEdge->getSourceBlock()))
            {
                return false;
            }
        }
        return true;
    };

    // The definitions of a local in the loop: their number, and the last one that was found.
    struct LocalDefs
    {
        unsigned             Count;
        GenTreeLclVarCommon* Def;
        BasicBlock*          Block;
    };

    JitHashTable<unsigned, JitSmallPrimitiveKeyFuncs<unsigned>, LocalDefs> localDefs(
        _compiler->getAllocator(CMK_Codegen));
    // The memory accesses and the indexes of bounds checks that every iteration gets to.
    ArrayStack<GenTreeIndir*> indirs(_compiler->getAllocator(CMK_Codegen));
    ArrayStack<GenTree*>      checkedIndexes(_compiler->getAllocator(CMK_Codegen));
    bool                      hasMemoryStore = false;

    // Whether this is a marker of ILC for an operation on a whole vector, see "lowerVectorMethod".
    auto isMarkerCall = [this](GenTreeCall* call) {
        return !isWasm() && (call->gtCallType == CT_USER_FUNC) &&
               StringRef(GetMangledMethodName(call->gtCallMethHnd)).starts_with("__naot_llvm_Vector");
    };

    // The parts of the loop that only some iterations get to and that can take long: each is what a block that polls
    // dominates. "poll" has these blocks.
    LoopGcPoll poll{LoopGcPoll::SlowBlocks, BAD_VAR_NUM, 0, {}};

    // Gets the block to poll in for a slow part that starts at "block". A poll in an inner loop that does not poll on
    // its back edges would be the only one there, on all of its iterations, so the poll goes in front of that loop.
    auto getPollBlock = [&](BasicBlock* block) {
        for (FlowGraphNaturalLoop* child = loop->GetChild(); child != nullptr;)
        {
            if (!child->ContainsBlock(block))
            {
                child = child->GetSibling();
            }
            else if (innerPolls[child->GetIndex()].Kind == LoopGcPoll::BackEdges)
            {
                child = child->GetChild();
            }
            else
            {
                block = child->GetHeader()->bbIDom;
                child = loop->GetChild();
            }
        }
        return block;
    };

    // Adds a block to a slow part. A part starts where the path to the block leaves the blocks that run on every
    // iteration, and polls in the nearest common dominator of its slow blocks. Fails if that would be all iterations.
    auto addSlowBlock = [&](BasicBlock* block) {
        block = getPollBlock(block);
        if (runsOnEveryIteration(block))
        {
            return false;
        }
        for (unsigned i = 0; i < poll.BlockCount; i++)
        {
            BasicBlock* common = getPollBlock(domTree->Intersect(poll.Blocks[i], block));
            if (!runsOnEveryIteration(common))
            {
                poll.Blocks[i] = common;
                return true;
            }
        }
        if (poll.BlockCount == ArrLen(poll.Blocks))
        {
            return false;
        }
        poll.Blocks[poll.BlockCount++] = block;
        return true;
    };

    auto isInSlowPart = [&](BasicBlock* block) {
        for (unsigned i = 0; i < poll.BlockCount; i++)
        {
            if (domTree->Dominates(poll.Blocks[i], block))
            {
                return true;
            }
        }
        return false;
    };

    // The helper that may run a static constructor returns at once after the first call for its type.
    auto isSlowCall = [&](GenTree* node) {
        return node->IsCall() && !isMarkerCall(node->AsCall()) &&
               (!node->AsCall()->IsHelperCall() ||
                !Compiler::s_helperCallProperties.MayRunCctor(node->AsCall()->GetHelperNum()));
    };

    const bool      hasInnerLoop = loop->GetChild() != nullptr;
    BasicBlockVisit scanResult   = loop->VisitLoopBlocks([&](BasicBlock* block) {
        // An exception leaves a loop that has all its blocks in one EH region. The handler is in another region, and
        // it would be one of the blocks of the loop if it went on in the loop.
        if (!BasicBlock::sameEHRegion(block, loop->GetHeader()) || !block->KindIs(BBJ_ALWAYS, BBJ_COND, BBJ_SWITCH))
        {
            return BasicBlockVisit::Abort;
        }

        // An inner loop can run its blocks many times in one iteration, without a poll.
        bool isSlow = false;
        for (FlowGraphNaturalLoop* child = loop->GetChild(); (child != nullptr) && !isSlow; child = child->GetSibling())
        {
            isSlow = child->ContainsBlock(block);
        }
        for (Statement* stmt = block->firstStmt(); (stmt != nullptr) && !isSlow; stmt = stmt->GetNextStmt())
        {
            for (GenTree* const node : stmt->TreeList())
            {
                isSlow |= isSlowCall(node);
            }
        }
        return (isSlow && !addSlowBlock(block)) ? BasicBlockVisit::Abort : BasicBlockVisit::Continue;
    });
    if (scanResult == BasicBlockVisit::Abort)
    {
        return pollBackEdges;
    }

    // If every iteration gets to a slow part, one poll on the back edge is less code than one in each part.
    if (poll.BlockCount > 1)
    {
        BitVecTraits            traits    = loop->GetDfsTree()->PostOrderTraits();
        BitVec                  visited   = BitVecOps::MakeEmpty(&traits);
        bool                    avoidsAll = false;
        ArrayStack<BasicBlock*> worklist(_compiler->getAllocator(CMK_Codegen));
        worklist.Push(loop->GetHeader());
        while (!worklist.Empty() && !avoidsAll)
        {
            BasicBlock* block = worklist.Pop();
            for (BasicBlock* const succ : block->Succs())
            {
                avoidsAll |= (succ == loop->GetHeader());
                if (loop->ContainsBlock(succ) && !isInSlowPart(succ) &&
                    BitVecOps::TryAddElemD(&traits, visited, succ->bbPostorderNum))
                {
                    worklist.Push(succ);
                }
            }
        }
        if (!avoidsAll)
        {
            return pollBackEdges;
        }
    }

    loop->VisitLoopBlocks([&](BasicBlock* block) {
        if (isInSlowPart(block))
        {
            return BasicBlockVisit::Continue;
        }

        bool isOnEveryIteration = runsOnEveryIteration(block);
        for (Statement* const stmt : block->Statements())
        {
            for (GenTree* const node : stmt->TreeList())
            {
                node->VisitLocalDefNodes(_compiler, [&](GenTreeLclVarCommon* def) {
                    LocalDefs* defs = localDefs.LookupPointerOrAdd(def->GetLclNum(), {0, nullptr, nullptr});
                    defs->Count++;
                    defs->Def   = def;
                    defs->Block = block;
                    hasMemoryStore |= _compiler->lvaGetDesc(def)->IsAddressExposed();
                    return GenTree::VisitResult::Continue;
                });

                if (node->IsCall())
                {
                    // LLVM code generation replaces a marker by a few instructions, which can be a store. A static
                    // constructor can store to memory too.
                    hasMemoryStore = true;
                }
                else if (!node->OperIsLocalStore() &&
                         (node->OperIsStore() || node->OperIsAtomicOp() || node->OperIs(GT_MEMORYBARRIER)))
                {
                    hasMemoryStore = true;
                }
#ifdef FEATURE_HW_INTRINSICS
                else if (node->OperIsHWIntrinsic() && node->AsHWIntrinsic()->OperIsMemoryStoreOrBarrier())
                {
                    hasMemoryStore = true;
                }
#endif // FEATURE_HW_INTRINSICS

                if (!isOnEveryIteration)
                {
                    continue;
                }

                // A null check does not have to access the memory.
                if (node->OperIsIndir() && !node->OperIs(GT_NULLCHECK))
                {
                    indirs.Push(node->AsIndir());
                }
                else if (node->OperIs(GT_BOUNDS_CHECK))
                {
                    checkedIndexes.Push(node->AsBoundsChk()->GetIndex());
                }
            }
        }
        return BasicBlockVisit::Continue;
    });

    if (poll.BlockCount == 0)
    {
        poll.Kind = LoopGcPoll::None;
    }

    // Whether nothing in the loop changes the value of a local.
    auto isInvariantLocal = [&](unsigned lclNum) {
        LclVarDsc* varDsc = _compiler->lvaGetDesc(lclNum);
        return !varDsc->IsAddressExposed() && !varDsc->lvPromoted && (localDefs.LookupPointer(lclNum) == nullptr) &&
               (!varDsc->lvIsStructField || (localDefs.LookupPointer(varDsc->lvParentLcl) == nullptr));
    };

    // Whether nothing in the loop changes the value of a tree.
    auto isInvariant = [&](GenTree* node, auto& isInvariant) -> bool {
        if (node->IsIntegralConst())
        {
            return true;
        }
        if (node->OperIs(GT_LCL_VAR))
        {
            return isInvariantLocal(node->AsLclVar()->GetLclNum());
        }
        if (node->OperIs(GT_ARR_LENGTH))
        {
            // The length of an array never changes.
            return isInvariant(node->AsArrLen()->ArrRef(), isInvariant);
        }
        if (node->OperIs(GT_IND))
        {
            return !hasMemoryStore && !node->AsIndir()->IsVolatile() &&
                   isInvariant(node->AsIndir()->Addr(), isInvariant);
        }
        if (node->OperIs(GT_ADD, GT_SUB, GT_MUL, GT_AND, GT_OR, GT_XOR, GT_LSH, GT_RSH, GT_RSZ) && !node->gtOverflowEx())
        {
            return isInvariant(node->gtGetOp1(), isInvariant) && isInvariant(node->gtGetOp2(), isInvariant);
        }
        if (node->OperIs(GT_CAST) && !node->gtOverflow())
        {
            return isInvariant(node->gtGetOp1(), isInvariant);
        }
        return false;
    };

    auto isInvariantInt = [&](GenTree* node) {
        return node->OperIs(GT_LCL_VAR) && _compiler->lvaGetDesc(node->AsLclVar())->TypeIs(TYP_INT) &&
               isInvariantLocal(node->AsLclVar()->GetLclNum());
    };

    // Follows the copies and additions that give a local its value in the next iteration, as in
    // "t = i - 1; i = t". Each of them must have a single definition that runs on every iteration. The
    // additions around the cycle that they form make up the step of the local. That is a constant other than zero,
    // or the value of the "int" local "stepLclNum", which is "BAD_VAR_NUM" for a constant.
    auto traceStep = [&](unsigned lclNum, int64_t* step, unsigned* stepLclNum) {
        struct Link
        {
            unsigned LclNum;
            int64_t  Addend;
            unsigned AddendLclNum;
        };
        Link      links[4];
        var_types type = _compiler->lvaGetDesc(lclNum)->TypeGet();
        for (int length = 1; length <= 4; length++)
        {
            LclVarDsc* varDsc = _compiler->lvaGetDesc(lclNum);
            LocalDefs* defs   = localDefs.LookupPointer(lclNum);
            if (varDsc->IsAddressExposed() || varDsc->lvPromoted || !varDsc->TypeIs(type) || (defs == nullptr) ||
                (defs->Count != 1) || !defs->Def->OperIs(GT_STORE_LCL_VAR) || !runsOnEveryIteration(defs->Block) ||
                (varDsc->lvIsStructField && (localDefs.LookupPointer(varDsc->lvParentLcl) != nullptr)))
            {
                return false;
            }

            Link     link{lclNum, 0, BAD_VAR_NUM};
            GenTree* value = defs->Def->Data();
            if (value->OperIs(GT_ADD, GT_SUB) && !value->gtOverflow() && value->TypeIs(type))
            {
                GenTree* op1 = value->gtGetOp1();
                GenTree* op2 = value->gtGetOp2();
                if (value->OperIs(GT_ADD) && isInvariantInt(op1))
                {
                    std::swap(op1, op2);
                }

                if (op2->IsIntegralConst())
                {
                    link.Addend = op2->AsIntConCommon()->IntegralValue();
                    link.Addend = value->OperIs(GT_SUB) ? -link.Addend : link.Addend;
                }
                else if ((type == TYP_INT) && isInvariantInt(op2))
                {
                    link.AddendLclNum = op2->AsLclVar()->GetLclNum();
                }
                else
                {
                    return false;
                }
                value = op1;
            }
            if (!value->OperIs(GT_LCL_VAR))
            {
                return false;
            }

            links[length - 1] = link;
            lclNum            = value->AsLclVar()->GetLclNum();
            for (int i = 0; i < length; i++)
            {
                if (links[i].LclNum != lclNum)
                {
                    continue;
                }

                *step       = 0;
                *stepLclNum = BAD_VAR_NUM;
                for (int j = i; j < length; j++)
                {
                    *step += links[j].Addend;
                    if (links[j].AddendLclNum != BAD_VAR_NUM)
                    {
                        if (*stepLclNum != BAD_VAR_NUM)
                        {
                            return false;
                        }
                        *stepLclNum = links[j].AddendLclNum;
                    }
                }
                return (*stepLclNum != BAD_VAR_NUM) ? (*step == 0)
                                                    : ((*step != 0) && (*step >= INT32_MIN) && (*step <= INT32_MAX));
            }
        }
        return false;
    };

    // The value of a temporary that has a single definition, such as a common subexpression, or the tree itself. The
    // value numbers are gone at this point.
    auto getSingleDefinition = [this](GenTree* node) {
        struct Search
        {
            unsigned LclNum;
            unsigned Defs;
            GenTree* Value;
        };
        for (int depth = 0; (depth < 4) && node->OperIs(GT_LCL_VAR); depth++)
        {
            Search     search{node->AsLclVar()->GetLclNum(), 0, nullptr};
            LclVarDsc* varDsc = _compiler->lvaGetDesc(search.LclNum);
            // The flag of a span length is lost with the definition, the fields of a struct change with it, and a local
            // smaller than an "int" truncates the value.
            if (!varDsc->TypeIs(TYP_INT) || varDsc->lvIsParam || varDsc->IsAddressExposed() ||
                varDsc->IsNeverNegative() || varDsc->lvIsStructField)
            {
                break;
            }
            for (BasicBlock* const block : _compiler->Blocks())
            {
                for (Statement* const stmt : block->Statements())
                {
                    _compiler->fgWalkTreePre(stmt->GetRootNodePointer(),
                                             [](GenTree** use, Compiler::fgWalkData* walkData) {
                        Search* data = static_cast<Search*>(walkData->pCallbackData);
                        if ((*use)->OperIsLocalStore() && ((*use)->AsLclVarCommon()->GetLclNum() == data->LclNum))
                        {
                            data->Defs++;
                            data->Value = (*use)->OperIs(GT_STORE_LCL_VAR) ? (*use)->AsLclVar()->Data() : nullptr;
                        }
                        return Compiler::WALK_CONTINUE;
                    }, &search);
                }
            }
            if ((search.Defs != 1) || (search.Value == nullptr) || !genActualTypeIsInt(search.Value))
            {
                break;
            }
            node = search.Value->gtEffectiveVal();
        }
        return node;
    };

    // The smallest and the largest value a limit can have.
    auto getLimitRange = [this, &getSingleDefinition](GenTree* limit, int64_t* min, int64_t* max) {
        // A length less a constant, as in "i <= span.Length - Vector128<int>.Count", stays that constant away from
        // "int.MaxValue". The subtraction is usually in a temporary before the loop.
        int64_t offset = 0;
        limit          = getSingleDefinition(limit);
        if (limit->OperIs(GT_ADD) && !limit->gtOverflow() && limit->gtGetOp2()->IsIntegralConst())
        {
            offset = limit->gtGetOp2()->AsIntConCommon()->IntegralValue();
            limit  = getSingleDefinition(limit->gtGetOp1());
        }

        *min = INT32_MIN;
        *max = INT32_MAX;
        if (limit->IsIntegralConst())
        {
            *min = *max = limit->AsIntConCommon()->IntegralValue();
        }
        else if (limit->OperIs(GT_ARR_LENGTH))
        {
            *min = 0;
            *max = CORINFO_Array_MaxLength;
        }
        else if (limit->IsNeverNegative(_compiler))
        {
            *min = 0;
        }

        *min += offset;
        *max += offset;
        if ((*min < INT32_MIN) || (*max > INT32_MAX))
        {
            // The addition can wrap around.
            *min = INT32_MIN;
            *max = INT32_MAX;
        }
    };

    // Whether a range test bounds the loop. "limit" is null for the bounds check of an array: its length is never
    // negative. The index is a local that steps, with or without an invariant value added to it. If the step is the
    // value of a local, the loop is only bounded when that is not zero, so this remembers the local in
    // "zeroStepLclNum" instead.
    unsigned zeroStepLclNum = BAD_VAR_NUM;
    auto isBoundedByRangeTest = [&](GenTree* index, GenTree* limit) {
        index = index->gtEffectiveVal();
        while (index->OperIs(GT_ADD, GT_SUB) && !index->gtOverflow())
        {
            if (isInvariant(index->gtGetOp2(), isInvariant))
            {
                index = index->gtGetOp1();
            }
            else if (isInvariant(index->gtGetOp1(), isInvariant))
            {
                index = index->gtGetOp2();
            }
            else
            {
                return false;
            }
        }

        int64_t  step;
        unsigned stepLclNum;
        if (!index->OperIs(GT_LCL_VAR) || !_compiler->lvaGetDesc(index->AsLclVar())->TypeIs(TYP_INT) ||
            !traceStep(index->AsLclVar()->GetLclNum(), &step, &stepLclNum))
        {
            return false;
        }

        if (limit != nullptr)
        {
            int64_t min;
            int64_t max;
            getLimitRange(limit->gtEffectiveVal(), &min, &max);
            if (min < 0)
            {
                return false;
            }
        }

        if (stepLclNum != BAD_VAR_NUM)
        {
            zeroStepLclNum = stepLclNum;
            return false;
        }

        JITDUMP("Loop " FMT_LP " steps V%02u by %lld through a range test\n", loop->GetIndex(),
                index->AsLclVar()->GetLclNum(), (long long)step);
        return true;
    };

    for (int i = 0; (i < checkedIndexes.Height()) && !hasInnerLoop; i++)
    {
        if (isBoundedByRangeTest(checkedIndexes.Bottom(i), nullptr))
        {
            return poll;
        }
    }

    // The amount that "address" moves by when "lclNum" grows by one, with everything else in it invariant.
    auto getAddressScale = [&](GenTree* address, unsigned lclNum, int64_t* scale, auto& getAddressScale) -> bool {
        if (address->OperIs(GT_LCL_VAR) && (address->AsLclVar()->GetLclNum() == lclNum))
        {
            *scale = 1;
            return true;
        }
        if (isInvariant(address, isInvariant))
        {
            *scale = 0;
            return true;
        }
        int64_t scale1;
        int64_t scale2;
        if (address->OperIs(GT_ADD, GT_SUB) && !address->gtOverflow() &&
            getAddressScale(address->gtGetOp1(), lclNum, &scale1, getAddressScale) &&
            getAddressScale(address->gtGetOp2(), lclNum, &scale2, getAddressScale))
        {
            *scale = address->OperIs(GT_ADD) ? (scale1 + scale2) : (scale1 - scale2);
            return true;
        }
        if (address->OperIs(GT_MUL, GT_LSH) && !address->gtOverflowEx() && address->gtGetOp2()->IsIntegralConst() &&
            getAddressScale(address->gtGetOp1(), lclNum, &scale1, getAddressScale))
        {
            int64_t factor = address->gtGetOp2()->AsIntConCommon()->IntegralValue();
            if (address->OperIs(GT_LSH))
            {
                if ((factor < 0) || (factor > 12))
                {
                    return false;
                }
                factor = int64_t(1) << factor;
            }
            if ((factor < -4096) || (factor > 4096))
            {
                return false;
            }
            *scale = scale1 * factor;
            return true;
        }
        // A cast to a narrower type than an address would keep the address in a small range.
        if (address->OperIs(GT_CAST) && !address->gtOverflow() &&
            (genTypeSize(address->AsCast()->CastToType()) >= TARGET_POINTER_SIZE) &&
            (genTypeSize(genActualType(address->gtGetOp1())) >= TARGET_POINTER_SIZE))
        {
            return getAddressScale(address->gtGetOp1(), lclNum, scale, getAddressScale);
        }
        return false;
    };

    // A 64-bit counter can take too long to reach its limit to wait for a GC, but not while it moves
    // through memory: the loop ends at the latest where the address space does, with a fault. (A "memmove" of
    // the same memory does not poll either.) So a loop is bounded that reads or writes, on every iteration, an
    // address that moves by a constant.
    //
    // On a 32-bit target, the address can only move by at most a page per iteration, so that it passes through the
    // unmapped low and high ends of the address space before it wraps around. That holds whatever the exit test of
    // the loop is, such as an unsigned "nuint" counter that steps by the size of a vector towards "length - size",
    // which the rules for "int" counters do not cover. "BoundedAddressLoops" is only set for systems that keep those
    // ends unmapped (not WASM).
    for (int i = 0; (i < indirs.Height()) && !hasInnerLoop; i++)
    {
        GenTree*             address = indirs.Bottom(i)->Addr();
        ArrayStack<unsigned> locals(_compiler->getAllocator(CMK_Codegen));
        collectLinearAddressLocals(address, &locals);
        for (int j = 0; j < locals.Height(); j++)
        {
            unsigned   lclNum = locals.Bottom(j);
            LclVarDsc* varDsc = _compiler->lvaGetDesc(lclNum);
            int64_t    step;
            unsigned   stepLclNum;
            int64_t    scale;
            if ((genTypeSize(varDsc->TypeGet()) < TARGET_POINTER_SIZE) || !traceStep(lclNum, &step, &stepLclNum) ||
                (stepLclNum != BAD_VAR_NUM) || !getAddressScale(address, lclNum, &scale, getAddressScale) ||
                (scale == 0))
            {
                continue;
            }

            if ((TARGET_POINTER_SIZE == 8) ||
                (m_context->BoundedAddressLoops && (step * scale >= -4096) && (step * scale <= 4096)))
            {
                JITDUMP("Loop " FMT_LP " steps the address of an access through V%02u by %lld\n", loop->GetIndex(),
                        lclNum, (long long)step);
                return poll;
            }
        }
    }

    // Whether every path from a test to "succ" leaves the loop, or gets to a poll. The slow part can start at "succ" as
    // well as at its poll, if not all iterations go there. Then the poll moves to "succ".
    auto leavesLoopOrPolls = [&](BasicBlock* succ, bool canMovePoll) {
        if (!loop->ContainsBlock(succ) || isInSlowPart(succ))
        {
            return true;
        }
        for (unsigned i = 0; (i < poll.BlockCount) && canMovePoll; i++)
        {
            if (domTree->Dominates(succ, poll.Blocks[i]) && !runsOnEveryIteration(succ) &&
                (getPollBlock(succ) == succ))
            {
                poll.Blocks[i] = succ;
                return true;
            }
        }
        return false;
    };

    // The blocks that run on every iteration dominate the source of each back edge.
    BasicBlock* test = loop->BackEdges()[0]->getSourceBlock();
    for (bool isHeader = false; !isHeader; test = test->bbIDom)
    {
        isHeader = (test == loop->GetHeader());
        if (!test->KindIs(BBJ_COND) || !runsOnEveryIteration(test) || (test->lastStmt() == nullptr))
        {
            continue;
        }

        GenTree* jtrue = test->lastStmt()->GetRootNode();
        if (!jtrue->OperIs(GT_JTRUE) || !jtrue->gtGetOp1()->OperIs(GT_LT, GT_LE, GT_GT, GT_GE, GT_NE, GT_EQ))
        {
            continue;
        }

        bool trueLeaves  = leavesLoopOrPolls(test->GetTrueTarget(), false);
        bool falseLeaves = leavesLoopOrPolls(test->GetFalseTarget(), false);
        if (!trueLeaves && !falseLeaves)
        {
            trueLeaves  = leavesLoopOrPolls(test->GetTrueTarget(), true);
            falseLeaves = !trueLeaves && leavesLoopOrPolls(test->GetFalseTarget(), true);
        }
        if ((trueLeaves == falseLeaves) ||
            (hasInnerLoop && !loop->ContainsBlock(trueLeaves ? test->GetTrueTarget() : test->GetFalseTarget())))
        {
            continue;
        }

        // The relation that keeps the loop going, as "relop(op1, op2)".
        GenTree*   relop     = jtrue->gtGetOp1();
        genTreeOps continues = !trueLeaves ? relop->OperGet() : GenTree::ReverseRelop(relop->OperGet());
        for (int i = 0; i < 2; i++)
        {
            GenTree* counter = (i == 0) ? relop->gtGetOp1() : relop->gtGetOp2();
            GenTree* limit   = (i == 0) ? relop->gtGetOp2() : relop->gtGetOp1();
            // As "counter oper limit".
            genTreeOps oper = (i == 0) ? continues : GenTree::SwapRelop(continues);
            if (!genActualTypeIsInt(limit))
            {
                continue;
            }

            // The counter changes by a constant on every iteration: "i = i + c" or "i = i - c". The test may
            // read a copy of it.
            int64_t  step;
            unsigned stepLclNum;
            if (counter->OperIs(GT_LCL_VAR) && _compiler->lvaGetDesc(counter->AsLclVar())->TypeIs(TYP_INT) &&
                isInvariant(limit, isInvariant) && traceStep(counter->AsLclVar()->GetLclNum(), &step, &stepLclNum) &&
                (stepLclNum == BAD_VAR_NUM))
            {
                // The test may see the value of the counter from another point of the iteration, or a few iterations
                // late through copies, but it goes on to see the value that is one step further every time.
                bool bounded = ((step == 1) || (step == -1)) && GenTree::StaticOperIs(oper, GT_LT, GT_GT, GT_NE);
                if (!bounded && !relop->IsUnsigned())
                {
                    int64_t min;
                    int64_t max;
                    getLimitRange(limit, &min, &max);
                    // The last value that continues the loop, plus the step, must not wrap around.
                    bounded = ((step > 0) && (oper == GT_LT) && (max - 1 + step <= INT32_MAX)) ||
                              ((step > 0) && (oper == GT_LE) && (max + step <= INT32_MAX)) ||
                              ((step < 0) && (oper == GT_GT) && (min + 1 + step >= INT32_MIN)) ||
                              ((step < 0) && (oper == GT_GE) && (min + step >= INT32_MIN));
                }
                if (bounded)
                {
                    JITDUMP("Loop " FMT_LP " steps V%02u by %lld to an invariant limit\n", loop->GetIndex(),
                            counter->AsLclVar()->GetLclNum(), (long long)step);
                    return poll;
                }
            }

            if (relop->IsUnsigned() && GenTree::StaticOperIs(oper, GT_LT, GT_LE) &&
                isBoundedByRangeTest(counter, limit))
            {
                return poll;
            }
        }
    }

    // A loop with slow parts would need more polls, in the blocks that lead to them.
    if ((zeroStepLclNum != BAD_VAR_NUM) && (poll.BlockCount == 0))
    {
        JITDUMP("Loop " FMT_LP " is bounded unless the step V%02u is zero\n", loop->GetIndex(), zeroStepLclNum);
        return {LoopGcPoll::ZeroStep, zeroStepLclNum, 0, {}};
    }

    return pollBackEdges;
}

//------------------------------------------------------------------------
// InsertEntryGcPoll: Poll for a GC on entry to methods that can make more
// than one call without looping.
//
// Recursion has no back edges for "MarkLoopsForGcPolls" to poll on. Most
// methods call something, so rather than polling in all of them, only
// methods with a path that makes two or more calls poll, before the second
// call of each such path. A path has no back edges here, since a trip around
// a loop polls if it makes a call. So a method makes at most one call before
// it polls or returns, also when it has a call in each branch of an "if".
// Code that runs without polling then only descends into callees, which the
// stack bounds, and returns from callees that were chains of such calls
// themselves. The methods that were on the stack at the last poll can make
// more calls before the next one, but only those on the rest of their paths.
// A method that can make several calls on one path, such as a tree walk, can
// run for an unbounded time without returning, so it polls.
//
// Tail calls need the stack to bound them. Explicit tail calls poll before
// the call ("lowerCall"). LLVM can turn self-recursion into a loop, so self-
// recursive methods poll before these calls. Methods with calls that the poll
// does not come before disable its tail call optimizations
// ("disable-tail-calls"), which would otherwise turn mutual recursion into a
// loop after inlining, or reuse the stack frame. On native targets,
// "RestrictUnpolledTailCalls" then limits this to the calls that can be part
// of a cycle.
//
// Not counted are calls that never return (they throw, and the dispatch of
// an exception polls), helper calls (they do not recurse into managed code,
// a class constructor runs once) and P/Invokes (which are safe points).
// A handler that only an exception leads to starts a path of its own for the
// same reason. Reverse P/Invoke methods wait for a GC on entry already.
//
void Llvm::InsertEntryGcPoll()
{
    if ((JitConfig.JitGcPollLoops() == 0) || _compiler->opts.IsReversePInvoke())
    {
        return;
    }

    FlowGraphDfsTree* dfsTree = _compiler->fgComputeDfs();
    // The most calls on a path up to the end of a block, by its postorder number. Two stands for two or more.
    unsigned*               callCounts = new (_compiler, CMK_Codegen) unsigned[dfsTree->GetPostOrderCount()];
    ArrayStack<BasicBlock*> pollBlocks(_compiler->getAllocator(CMK_Codegen));     // Those that need the poll.
    ArrayStack<BasicBlock*> tailCallBlocks(_compiler->getAllocator(CMK_Codegen)); // Those that may have a tail call.
    for (unsigned i = dfsTree->GetPostOrderCount(); i > 0; i--)
    {
        BasicBlock* block     = dfsTree->GetPostOrder(i - 1);
        unsigned    callCount = 0;
        for (BasicBlock* const pred : block->PredBlocks())
        {
            // The source of a back edge does not have a higher number than its target.
            if (dfsTree->Contains(pred) && (pred->bbPostorderNum > block->bbPostorderNum))
            {
                callCount = max(callCount, callCounts[pred->bbPostorderNum]);
            }
        }

        bool needsPoll       = false;
        bool mayHaveTailCall = false;
        for (Statement* const stmt : block->Statements())
        {
            for (GenTree* const node : stmt->TreeList())
            {
                if (!node->IsCall() || node->AsCall()->IsHelperCall() || node->AsCall()->IsUnmanaged())
                {
                    continue;
                }

                GenTreeCall* call = node->AsCall();
                if (!call->IsNoReturn())
                {
                    callCount = min(callCount + 1, 2u);
                    needsPoll |= (callCount == 2);
                }
                if ((call->gtCallType == CT_USER_FUNC) && (call->gtCallMethHnd == m_info->compMethodHnd))
                {
                    needsPoll = true;
                }
                // LLVM only makes a tail call of a call that a return follows. For a call that never returns, that is
                // the case with emulated exceptions, which propagate by returns.
                mayHaveTailCall |= !call->IsNoReturn() || (m_ehModel == CORINFO_LLVM_EH_EMULATED);
            }
        }
        callCounts[block->bbPostorderNum] = callCount;

        if (needsPoll)
        {
            pollBlocks.Push(block);
        }
        if (mayHaveTailCall)
        {
            tailCallBlocks.Push(block);
        }
    }

    if (pollBlocks.Empty())
    {
        // Keep LLVM from removing the calls that bound this method's time without a poll.
        m_disableTailCalls = !tailCallBlocks.Empty();
        return;
    }

    FlowGraphDominatorTree* domTree = nullptr;
    BasicBlock*             block   = getEntryGcPollBlock(pollBlocks, dfsTree, &domTree);
    if (block != _compiler->fgFirstBB)
    {
        for (int i = 0; i < tailCallBlocks.Height(); i++)
        {
            m_disableTailCalls |= !domTree->Dominates(block, tailCallBlocks.Bottom(i));
        }
    }

    JITDUMP("Inserting a GC poll on entry in " FMT_BB "%s\n", block->bbNum,
            m_disableTailCalls ? ", which does not come before all calls" : "");
    if (_compiler->opts.OptimizationEnabled())
    {
        // Check the trap flag inline, like the loop polls, rather than call the poll helper on every entry:
        // a block that ends in the check runs before the rest of the method, or before the block that
        // dominates the calls, so that the paths that make at most one call do not poll.
        if (block == _compiler->fgFirstBB)
        {
            _compiler->fgCreateNewInitBB();
            block = _compiler->fgFirstBB;
        }
        else
        {
            // The statements move to a new block after "block", which then holds only the check.
            _compiler->fgSplitBlockAtBeginning(block);
        }
        _compiler->fgCreateGCPoll(Compiler::GCPOLL_INLINE, block);
        return;
    }

    // A call poll in a block marked for one goes at its start. The first block has no predecessors, so no
    // back edge leaves it and "MarkLoopsForGcPolls" has not marked it for "fgInsertGCPolls".
    assert(!block->HasFlag(BBF_NEEDS_GCPOLL));
    block->SetFlags(BBF_NEEDS_GCPOLL);
    BasicBlock* pollBlock = _compiler->fgCreateGCPoll(Compiler::GCPOLL_CALL, block);
    assert(pollBlock == block);
    block->RemoveFlags(BBF_NEEDS_GCPOLL);
}

//------------------------------------------------------------------------
// getEntryGcPollBlock: Find the block for the poll of "InsertEntryGcPoll".
//
// Arguments:
//    pollBlocks - The blocks that need the poll: those with a call that is not
//                 the first one on some path, and those where the method calls
//                 itself. There is at least one.
//    dfsTree    - The depth-first search tree of the flow graph
//    pDomTree   - [out] The dominator tree of the flow graph. Only set when
//                 the returned block is not the first one.
//
// Return Value:
//    The nearest common dominator of the blocks outside of loops, so that
//    the paths that make at most one call, such as the base case of a
//    recursion, do not poll. The first block if there is no such block.
//
// Notes:
//    The poll still runs once before the second call of each path: it is on
//    all paths to the blocks that it dominates. So a path makes at most one
//    call before it gets to the poll, and at most one in all if it does not
//    get there. If LLVM turns self-recursion into a loop, the poll is on that
//    loop's path too, since it dominates the recursive call.
//
BasicBlock* Llvm::getEntryGcPollBlock(ArrayStack<BasicBlock*>& pollBlocks,
                                      FlowGraphDfsTree*        dfsTree,
                                      FlowGraphDominatorTree** pDomTree)
{
    BasicBlock* firstBlock = _compiler->fgFirstBB;
    if (!m_context->SinkEntryGcPoll || (_compiler->compHndBBtabCount != 0))
    {
        return firstBlock;
    }

    FlowGraphNaturalLoops* loops = FlowGraphNaturalLoops::Find(dfsTree);
    if (loops->ImproperLoopHeaders() != 0)
    {
        return firstBlock;
    }
    FlowGraphDominatorTree* domTree = FlowGraphDominatorTree::Build(dfsTree);
    BlockToNaturalLoopMap* blockToLoop = BlockToNaturalLoopMap::Build(loops);

    BasicBlock* block = pollBlocks.Bottom();
    for (int i = 1; i < pollBlocks.Height(); i++)
    {
        block = domTree->Intersect(block, pollBlocks.Bottom(i));
    }
    while ((block != nullptr) && (blockToLoop->GetLoop(block) != nullptr))
    {
        block = block->bbIDom;
    }

    // "fgCreateGCPoll" puts the poll at the start of a block marked for one, which a loop poll may have taken.
    if ((block == nullptr) || block->HasFlag(BBF_NEEDS_GCPOLL))
    {
        return firstBlock;
    }
    *pDomTree = domTree;
    return block;
}

void Llvm::Lower()
{
    initializeFunclets();
    initializeLlvmArgInfo();
    lowerBlocks();
    lowerDissolveDependentlyPromotedLocals();
}

void Llvm::initializeFunclets()
{
    if (!_compiler->ehAnyFunclets())
    {
        return;
    }

    // Our exception handling only needs a subset of handlers to be true funclets.
    unsigned short funcIdx = 1;
    for (unsigned ehIndex = _compiler->compHndBBtabCount - 1; ehIndex != -1; ehIndex--)
    {
        EHblkDsc* ehDsc = _compiler->ehGetDsc(ehIndex);
        if (ehDsc->HasFilter())
        {
            // Filters are funclets because they must be invokable by the first pass.
            ehDsc->ebdFilterFuncIndex = funcIdx++;
            FuncInfoDsc* funcInfo = _compiler->funGetFunc(ehDsc->ebdFilterFuncIndex);
            funcInfo->funKind = FUNC_FILTER;
            funcInfo->funEHIndex = static_cast<unsigned short>(ehIndex);
        }

        if (ehDsc->HasFinallyHandler())
        {
            // Finallys are funclets because they have multiple (EH and normal) entries and exits.
            ehDsc->ebdFuncIndex = funcIdx++;
            FuncInfoDsc* funcInfo = _compiler->funGetFunc(ehDsc->ebdFuncIndex);
            funcInfo->funKind = FUNC_HANDLER;
            funcInfo->funEHIndex = static_cast<unsigned short>(ehIndex);
        }
        // It is up to us to decide what "ebdFuncIndex" should mean for handlers that
        // are not funclets. It is convenient to make it refer to the enclosing funclet.
        else if (ehDsc->ebdEnclosingHndIndex != EHblkDsc::NO_ENCLOSING_INDEX)
        {
            ehDsc->ebdFuncIndex = _compiler->ehGetDsc(ehDsc->ebdEnclosingHndIndex)->ebdFuncIndex;
        }
        else
        {
            ehDsc->ebdFuncIndex = ROOT_FUNC_IDX;
        }
    }

    _compiler->compFuncInfoCount = funcIdx;
}

// LLVM Arg layout:
//    - Shadow stack (if required)
//    - This pointer (if required)
//    - Return buffer (if required)
//    - Generic context (if required)
//    - Async continuation (if required)
//    - Rest of the args passed as LLVM parameters
//
void Llvm::initializeLlvmArgInfo()
{
    unsigned nextLlvmArgNum = 0;
    bool isManagedAbi = !_compiler->opts.IsReversePInvoke();

    m_shadowStackLclNum = _compiler->lvaGrabTempWithImplicitUse(true DEBUGARG("shadowstack"));
    LclVarDsc* shadowStackVarDsc = _compiler->lvaGetDesc(m_shadowStackLclNum);
    shadowStackVarDsc->lvType = TYP_I_IMPL;
    shadowStackVarDsc->lvCorInfoType = CORINFO_TYPE_PTR;
    if (isManagedAbi)
    {
        shadowStackVarDsc->lvLlvmArgNum = nextLlvmArgNum++;
        shadowStackVarDsc->lvIsParam = true;
    }

    if (m_info->compThisArg != BAD_VAR_NUM)
    {
        LclVarDsc* thisVarDsc = _compiler->lvaGetDesc(m_info->compThisArg);
        thisVarDsc->lvCorInfoType = toCorInfoType(thisVarDsc->TypeGet());
    }

    if (m_info->compRetBuffArg != BAD_VAR_NUM)
    {
        // The return buffer is always pinned in our calling convention, so that we can pass it as an LLVM argument.
        LclVarDsc* retBufVarDsc = _compiler->lvaGetDesc(m_info->compRetBuffArg);
        assert(retBufVarDsc->TypeGet() == TYP_I_IMPL);
        retBufVarDsc->lvCorInfoType = CORINFO_TYPE_PTR;
    }

    if (m_info->compTypeCtxtArg != BAD_VAR_NUM)
    {
        _compiler->lvaGetDesc(m_info->compTypeCtxtArg)->lvCorInfoType = CORINFO_TYPE_PTR;
    }

    if (_compiler->lvaAsyncContinuationArg != BAD_VAR_NUM)
    {
        _compiler->lvaGetDesc(_compiler->lvaAsyncContinuationArg)->lvCorInfoType = CORINFO_TYPE_CLASS;
    }

    for (unsigned lclNum = 0; lclNum < m_info->compArgsCount; lclNum++)
    {
        LclVarDsc* varDsc = _compiler->lvaGetDesc(lclNum);

        if (_compiler->lvaIsImplicitByRefLocal(lclNum))
        {
            // Implicit byrefs in our calling convention always point to the stack.
            assert(varDsc->TypeGet() == TYP_BYREF);
            varDsc->lvType = TYP_I_IMPL;
            varDsc->lvCorInfoType = CORINFO_TYPE_PTR;
        }

        varDsc->lvLlvmArgNum = nextLlvmArgNum++;
    }

    _llvmArgCount = nextLlvmArgNum;
}

void Llvm::lowerBlocks()
{
    for (BasicBlock* block : _compiler->Blocks())
    {
        lowerBlock(block);
    }
}

void Llvm::lowerBlock(BasicBlock* block)
{
    LIR::Range& blockRange = LIR::AsRange(block);

    // Explicit void-returning tailcalls omit the importation of GT_RETURN. Compensate for this quirk.
    if (block->KindIs(BBJ_RETURN) &&
        (blockRange.IsEmpty() || !blockRange.LastNode()->OperIs(GT_RETURN, GT_RETURN_SUSPEND)))
    {
        noway_assert(_compiler->info.compRetType == TYP_VOID);
        blockRange.InsertAtEnd(new (_compiler, GT_RETURN) GenTreeOp(GT_RETURN, TYP_VOID));
    }

    lowerRange(block, blockRange);
}

void Llvm::lowerRange(BasicBlock* block, LIR::Range& range)
{
    BasicBlock* savedBlock = m_currentBlock;
    LIR::Range* savedRange = m_currentRange;
    m_currentBlock = block;
    m_currentRange = &range;

    for (GenTree* node : range)
    {
        lowerNode(node);
    }

    INDEBUG(range.CheckLIR(_compiler, /* checkUnusedValues */ true));

    m_currentBlock = savedBlock;
    m_currentRange = savedRange;
}

void Llvm::lowerNode(GenTree* node)
{
    lowerCollectOptimizationFacts(node);

    switch (node->OperGet())
    {
        case GT_LCL_VAR:
        case GT_LCL_FLD:
        case GT_LCL_ADDR:
        case GT_STORE_LCL_VAR:
        case GT_STORE_LCL_FLD:
            lowerLocal(node->AsLclVarCommon());
            break;

        case GT_CALL:
            lowerCall(node->AsCall());
            break;

        case GT_XAND:
        case GT_XORR:
        case GT_XADD:
        case GT_XCHG:
        case GT_CMPXCHG:
        case GT_IND:
        case GT_BLK:
        case GT_NULLCHECK:
        case GT_STOREIND:
            lowerIndir(node->AsIndir());
            break;

        case GT_STORE_BLK:
            lowerStoreBlk(node->AsBlk());
            break;

        case GT_ARR_LENGTH:
        case GT_MDARR_LENGTH:
        case GT_MDARR_LOWER_BOUND:
            lowerArrLength(node->AsArrCommon());
            break;

        case GT_RETURN:
            lowerReturn(node->AsUnOp());
            break;

        case GT_RETURN_SUSPEND:
            lowerReturnSuspend(node->AsUnOp());
            break;

        default:
            break;
    }
}

void Llvm::lowerLocal(GenTreeLclVarCommon* node)
{
    lowerFieldOfDependentlyPromotedStruct(node);

    if (node->OperIs(GT_STORE_LCL_VAR))
    {
        lowerStoreLcl(node->AsLclVarCommon());
    }

    if (node->TypeIs(TYP_STRUCT) && node->OperIsLocalStore())
    {
        GenTree* value = node->Data();
        if (genActualTypeIsInt(value))
        {
            value->SetContained();
        }
        else if (node->OperIs(GT_STORE_LCL_FLD))
        {
            // "STORE_LCL_VAR"s already normalized by "lowerStoreLcl".
            node->AsLclFld()->SetLayout(value->GetLayout(_compiler));
        }
    }

    if (node->OperIsLocalField() || node->OperIs(GT_LCL_ADDR))
    {
        // Indicates that this local is to live on the LLVM frame, and will not participate in SSA.
        _compiler->lvaGetDesc(node)->lvHasLocalAddr = 1;
    }
}

void Llvm::lowerStoreLcl(GenTreeLclVarCommon* storeLclNode)
{
    assert(storeLclNode->OperIs(GT_STORE_LCL_VAR));
    unsigned lclNum = storeLclNode->GetLclNum();
    LclVarDsc* varDsc = _compiler->lvaGetDesc(lclNum);
    GenTree* data = storeLclNode->gtGetOp1();

    if (_compiler->opts.OptimizationEnabled() && varDsc->TypeIs(TYP_REF) && data->OperIs(GT_IND))
    {
        recordLoadedObject(data, varDsc->lvClassHnd);
    }

    unsigned convertToStoreLclFldLclNum = BAD_VAR_NUM;
    if (varDsc->CanBeReplacedWithItsField(_compiler))
    {
        convertToStoreLclFldLclNum = varDsc->lvFieldLclStart;
    }
    else if (storeLclNode->TypeIs(TYP_STRUCT))
    {
        if (data->TypeIs(TYP_STRUCT))
        {
            LIR::Use dataUse(CurrentRange(), &storeLclNode->gtOp1, storeLclNode);
            data = normalizeStructUse(dataUse, varDsc->GetLayout());
        }
        else if (data->OperIsInitVal())
        {
            // We need the local's address to create a memset.
            convertToStoreLclFldLclNum = lclNum;
        }
    }

    if (convertToStoreLclFldLclNum != BAD_VAR_NUM)
    {
        storeLclNode->SetOper(GT_STORE_LCL_FLD);
        storeLclNode->SetLclNum(convertToStoreLclFldLclNum);
        storeLclNode->AsLclFld()->SetLclOffs(0);
        storeLclNode->AsLclFld()->SetLayout(varDsc->GetLayout());

        if (storeLclNode->IsPartialLclFld(_compiler))
        {
            storeLclNode->gtFlags |= GTF_VAR_USEASG;
        }
    }
}

void Llvm::lowerFieldOfDependentlyPromotedStruct(GenTree* node)
{
    if (node->OperIsLocal() || node->OperIs(GT_LCL_ADDR))
    {
        GenTreeLclVarCommon* lclVar = node->AsLclVarCommon();
        uint16_t             offset = lclVar->GetLclOffs();
        LclVarDsc*           varDsc = _compiler->lvaGetDesc(lclVar->GetLclNum());

        if (_compiler->lvaIsFieldOfDependentlyPromotedStruct(varDsc))
        {
            bool isValueUse = node->OperIs(GT_LCL_VAR);

            switch (node->OperGet())
            {
                case GT_LCL_VAR:
                    lclVar->SetOper(GT_LCL_FLD);
                    break;

                case GT_STORE_LCL_VAR:
                    lclVar->SetOper(GT_STORE_LCL_FLD);
                    if (lclVar->IsPartialLclFld(_compiler))
                    {
                        lclVar->gtFlags |= GTF_VAR_USEASG;
                    }
                    break;

                default:
                    break;
            }

            // TODO-LLVM: moves narrow reads of promoted fields to their low bytes; remove once the JIT supports a
            // target byte order that differs from the host. See issue #394.
            // On a big-endian target the low bytes of the field are at its end: a small (normalize-on-load) field
            // read as an int loads its own type, and an int read of a long field moves to the low half.
            if ((JitConfig.JitBigEndian() != 0) && isValueUse && varTypeIsIntegral(varDsc) && varTypeIsIntegral(node))
            {
                unsigned fieldSize = genTypeSize(varDsc);
                unsigned nodeSize  = genTypeSize(node);
                if (nodeSize > fieldSize)
                {
                    node->ChangeType(varDsc->TypeGet());
                }
                else if (nodeSize < fieldSize)
                {
                    offset += static_cast<uint16_t>(fieldSize - nodeSize);
                }
            }

            lclVar->SetLclNum(varDsc->lvParentLcl);
            lclVar->AsLclFld()->SetLclOffs(varDsc->lvFldOffset + offset);

            if ((node->gtFlags & GTF_VAR_DEF) != 0)
            {
                if (lclVar->IsPartialLclFld(_compiler))
                {
                    node->gtFlags |= GTF_VAR_USEASG;
                }
            }
        }
    }
}

void Llvm::lowerCall(GenTreeCall* callNode)
{
    // Explicit candidates remain normal calls until LLVM checks the final signatures.
    assert(!callNode->IsTailCall());

    if (callNode->IsHelperCall(CORINFO_HELP_RETHROW))
    {
        lowerRethrow(callNode);
    }

    // Doing this early simplifies code below.
    callNode->gtArgs.MoveLateToEarly();

    if (!_compiler->opts.IsReversePInvoke() && tryUnrollSpanHelper(callNode))
    {
        return;
    }

    if (callNode->NeedsNullCheck() || callNode->IsVirtualStub() ||
        callNode->IsHelperCall(CORINFO_HELP_GVMLOOKUP_FOR_SLOT))
    {
        // Virtual stub calls: our stubs don't handle null "this", as we presume doing
        // the check here has better chances for its elimination as redundant (by LLVM).
        // The same applies to the generic virtual method lookup, which shares the stub.
        insertNullCheckForCall(callNode);
    }

    if (callNode->IsVirtualStub())
    {
        lowerVirtualStubCall(callNode);
    }
    else if (callNode->IsDelegateInvoke())
    {
        lowerDelegateInvoke(callNode);
    }
    else if ((callNode->gtCallType == CT_USER_FUNC) && (callNode->gtControlExpr == nullptr) &&
             (callNode->gtEntryPoint.handle == nullptr) && !callNode->IsUnmanaged())
    {
        // Direct calls synthesized by the Jit (the async transformation creates a number of them) do not
        // come with an entry point, as upstream only needs it recorded for R2R. Codegen always needs it.
        assert(!callNode->IsVirtual());
        m_info->compCompHnd->getFunctionEntryPoint(callNode->gtCallMethHnd, &callNode->gtEntryPoint);
    }

    // Leaf RuntimeImports already have a direct entry point. Use the native ABI without
    // building a P/Invoke cell or passing the managed shadow stack.
    CorInfoCallConvExtension convention = CorInfoCallConvExtension::Managed;
    bool nativeLeaf = (callNode->gtCallType == CT_USER_FUNC) && !callNode->IsUnmanaged() &&
                      (callNode->gtControlExpr == nullptr) && (callNode->gtEntryPoint.accessType == IAT_VALUE) &&
                      (callNode->gtEntryPoint.handle != nullptr) &&
                      GetSignatureForMethodSymbol(callNode->gtEntryPoint.handle, nullptr, &convention);
    if (nativeLeaf)
    {
        callNode->gtFlags |= GTF_CALL_UNMANAGED;
        callNode->gtCallMoreFlags |= GTF_CALL_M_SUPPRESS_GC_TRANSITION;
        callNode->unmgdCallConv = convention;
    }

    lowerCallReturn(callNode);
    lowerCallToShadowStack(callNode);

    if (callNode->IsUnmanaged() && !nativeLeaf)
    {
        lowerUnmanagedCall(callNode);
    }

    if ((callNode->gtCallMoreFlags & GTF_CALL_M_LLVM_TAILCALL) != 0)
    {
        const llvm::Triple& triple = m_context->Module.getTargetTriple();
        if (((triple.getArch() != llvm::Triple::x86_64) && !triple.isAArch64()) ||
            ((m_ehModel != CORINFO_LLVM_EH_EMULATED) && (m_ehModel != CORINFO_LLVM_EH_NATIVE)) ||
            _compiler->opts.compDbgCode)
        {
            callNode->gtCallMoreFlags &= ~GTF_CALL_M_LLVM_TAILCALL;
        }
        else if (JitConfig.JitGcPollLoops())
        {
            // Mutual tail recursion can form an unbounded loop without any ordinary back edges.
            // Insert this before LSSA so it can protect any GC arguments across the poll.
            GenTreeCall* poll = _compiler->gtNewHelperCallNode(CORINFO_HELP_POLL_GC, TYP_VOID);
            CurrentRange().InsertBefore(callNode, poll);
            lowerNode(poll);
        }
    }

    // If there is a no return, or always throw call, delete the dead code so we can add unreachable
    // statement immediately, and not after any dead RET.
    if (_compiler->fgIsThrow(callNode) || callNode->IsNoReturn())
    {
        while (CurrentRange().LastNode() != callNode)
        {
            CurrentRange().Remove(CurrentRange().LastNode(), /* markOperandsUnused */ true);
        }

        if (!CurrentBlock()->KindIs(BBJ_THROW))
        {
            _compiler->fgConvertBBToThrowBB(CurrentBlock());
        }
    }
}

//------------------------------------------------------------------------
// tryUnrollSpanHelper: Expand a small copy or comparison of a known size in place.
//
// Arguments:
//    callNode - The call to "SpanHelpers.Memmove" or "SpanHelpers.SequenceEqual"
//
// Return Value:
//    Whether the call was replaced.
//
// Notes:
//    The helpers are big functions that check the size and branch on it. With a constant size, a few loads and
//    stores do the work, as they do for the JIT of the CLR (where "Lowering::LowerCallMemmove" and
//    "LowerCallMemcmp" do the same). A copy loads all of the source before it stores: this is also correct when
//    the memory overlaps.
//
bool Llvm::tryUnrollSpanHelper(GenTreeCall* callNode)
{
    // TODO-LLVM: the expansion slowed down "String.IndexOf" by 15% on x86, together with the bounded loops above,
    // and did not speed up any of the span benchmarks there; look at this again once its cause is known.
    if (isI386() || !_compiler->opts.OptimizationEnabled() || !callNode->IsSpecialIntrinsic() ||
        (callNode->gtArgs.CountUserArgs() != 3))
    {
        return false;
    }

    NamedIntrinsic intrinsic = _compiler->lookupNamedIntrinsic(callNode->gtCallMethHnd);
    bool           isCopy    = (intrinsic == NI_System_SpanHelpers_Memmove);
    if (!isCopy && (intrinsic != NI_System_SpanHelpers_SequenceEqual))
    {
        return false;
    }

    GenTree* sizeNode = callNode->gtArgs.GetUserArgByIndex(2)->GetNode();
    if (!sizeNode->IsIntegralConst())
    {
        return false;
    }
    ssize_t size = sizeNode->AsIntCon()->IconValue();
    if ((size <= 0) || (size > (isCopy ? 64 : 32)))
    {
        return false;
    }

    GenTree* firstNode  = callNode->gtArgs.GetUserArgByIndex(0)->GetNode();
    GenTree* secondNode = callNode->gtArgs.GetUserArgByIndex(1)->GetNode();

    // Everything is inserted before the call, which stays in place as a NOP so that this lowering can go on.
    auto insert = [this, callNode](GenTree* node) {
        CurrentRange().InsertBefore(callNode, node);
        lowerNode(node);
        return node;
    };

    if (isCopy)
    {
        ClassLayout* layout = _compiler->typGetBlkLayout(static_cast<unsigned>(size));
        GenTree*     load   = insert(_compiler->gtNewBlkIndir(layout, secondNode, GTF_IND_UNALIGNED));
        insert(_compiler->gtNewStoreBlkNode(layout, firstNode, load, GTF_IND_UNALIGNED));
        CurrentRange().Remove(sizeNode);
        callNode->gtBashToNOP();
        return true;
    }

    // Compare the memory in chunks, the last of them overlapping the one before when the size does not divide.
    unsigned  chunkSize = (size >= 8) ? 8 : (size >= 4) ? 4 : (size >= 2) ? 2 : 1;
    var_types chunkType = (chunkSize == 8) ? TYP_LONG : (chunkSize == 4) ? TYP_INT : (chunkSize == 2) ? TYP_USHORT : TYP_UBYTE;
    var_types actualType = genActualType(chunkType);

    unsigned offsets[5];
    unsigned chunkCount = 0;
    for (unsigned offset = 0; offset + chunkSize < static_cast<unsigned>(size); offset += chunkSize)
    {
        offsets[chunkCount++] = offset;
    }
    offsets[chunkCount++] = static_cast<unsigned>(size) - chunkSize;

    // The addresses are used once per chunk.
    GenTree* bases[2]         = {firstNode, secondNode};
    unsigned addressLocals[2] = {BAD_VAR_NUM, BAD_VAR_NUM};
    for (int i = 0; (i < 2) && (chunkCount > 1); i++)
    {
        LIR::Use use;
        bool     found = CurrentRange().TryGetUse(bases[i], &use);
        assert(found);
        addressLocals[i] = representAsLclVar(use);
        bases[i]         = use.Def();
    }

    auto address = [&](int i, unsigned offset, bool first) -> GenTree* {
        GenTree* base = bases[i];
        if (!first)
        {
            base = insert(_compiler->gtNewLclvNode(addressLocals[i], genActualType(bases[i])));
        }
        if (offset == 0)
        {
            return base;
        }
        GenTree* offsetNode = insert(_compiler->gtNewIconNode(offset, TYP_I_IMPL));
        return insert(_compiler->gtNewOperNode(GT_ADD, base->TypeGet(), base, offsetNode));
    };

    GenTree* combined = nullptr;
    for (unsigned i = 0; i < chunkCount; i++)
    {
        // The first chunk reads the original address nodes, the others read the locals that hold their values.
        GenTree* left  = insert(_compiler->gtNewIndir(chunkType, address(0, offsets[i], i == 0), GTF_IND_UNALIGNED));
        GenTree* right = insert(_compiler->gtNewIndir(chunkType, address(1, offsets[i], i == 0), GTF_IND_UNALIGNED));
        GenTree* diff  = insert(_compiler->gtNewOperNode(GT_XOR, actualType, left, right));
        combined       = (combined == nullptr) ? diff : insert(_compiler->gtNewOperNode(GT_OR, actualType, combined, diff));
    }
    GenTree* zero   = insert(_compiler->gtNewZeroConNode(actualType));
    GenTree* result = insert(_compiler->gtNewOperNode(GT_EQ, TYP_INT, combined, zero));

    LIR::Use callUse;
    if (CurrentRange().TryGetUse(callNode, &callUse))
    {
        callUse.ReplaceWith(result);
    }
    else
    {
        result->SetUnusedValue();
    }
    CurrentRange().Remove(sizeNode);
    callNode->gtBashToNOP();
    return true;
}

void Llvm::lowerRethrow(GenTreeCall* callNode)
{
    assert(callNode->IsHelperCall(CORINFO_HELP_RETHROW));

    // Language in ECMA 335 I.12.4.2.8.2.2 clearly states that rethrows nested inside finallys are
    // legal, however, neither C# nor the old verification system allow this. CoreCLR behavior was
    // not tested. Implementing this is possible, but for now we punt.
    EHblkDsc* ehDsc = _compiler->ehGetDsc(CurrentBlock()->getHndIndex());
    if (!ehDsc->HasCatchHandler())
    {
        IMPL_LIMITATION("Nested rethrow");
    }

    // A rethrow is a special throw that preserves the stack trace. Our helper we use for rethrow has
    // the equivalent of a managed signature "void (object)", i. e. takes the caught exception object
    // explicitly. Add it here, before the general call lowering.
    assert(callNode->gtArgs.IsEmpty());

    // By IR invariants, CATCH_ARG must either be the first node in a handler, or not present at all.
    BasicBlock* catchArgBlock = ehDsc->ebdHndBeg;
    LIR::Range& catchArgRange = LIR::AsRange(catchArgBlock);
    GenTree* nonPhiNode = FirstNonPhiNode(catchArgRange);
    GenTree* catchArgNode;
    if ((nonPhiNode == nullptr) || !nonPhiNode->OperIs(GT_CATCH_ARG))
    {
#ifdef DEBUG
        for (GenTree* node : catchArgRange)
        {
            assert(!node->OperIs(GT_CATCH_ARG));
        }
#endif // DEBUG

        catchArgNode = new (_compiler, GT_CATCH_ARG) GenTree(GT_CATCH_ARG, TYP_REF);
        catchArgNode->gtFlags |= GTF_ORDER_SIDEEFF;
        catchArgNode->SetUnusedValue();
        catchArgRange.InsertBefore(nonPhiNode, catchArgNode);
    }
    else
    {
        catchArgNode = nonPhiNode;
    }

    LIR::Use use;
    GenTree* excObj;
    bool isUsedAlready = catchArgRange.TryGetUse(catchArgNode, &use);
    if (!isUsedAlready && (catchArgBlock == CurrentBlock()))
    {
        excObj = catchArgNode;
    }
    else
    {
        unsigned catchArgLclNum = _compiler->lvaGrabTemp(true DEBUGARG("exception object for rethrow"));
        if (isUsedAlready)
        {
            use.ReplaceWithLclVar(_compiler, catchArgLclNum);
        }
        else
        {
            GenTree* store = _compiler->gtNewTempStore(catchArgLclNum, catchArgNode);
            catchArgRange.InsertAfter(catchArgNode, store);
        }

        excObj = _compiler->gtNewLclVarNode(catchArgLclNum);
        CurrentRange().InsertBefore(callNode, excObj);
    }

    catchArgNode->ClearUnusedValue();
    callNode->gtArgs.PushFront(_compiler, NewCallArg::Primitive(excObj, CORINFO_TYPE_CLASS));
}

void Llvm::lowerIndir(GenTreeIndir* indirNode)
{
    if (indirNode->OperIs(GT_IND, GT_STOREIND))
    {
        // Indirections that exist at this point were written in terms of pointers. Those that the shadow stack
        // allocator creates for locals do not get here.
        m_indirRegions.Set(indirNode, LlvmMemoryRegion::Heap);
        if (_compiler->opts.OptimizationEnabled())
        {
            recordFieldObjects(indirNode);
        }
    }

    lowerIndirAlignment(indirNode);
    lowerAddressToAddressMode(indirNode);
}

//------------------------------------------------------------------------
// recordFieldObjects: Record what an access to a field tells about the
// objects of loaded references.
//
// Arguments:
//    indirNode - The "GT_IND" or "GT_STOREIND" node, with its address not yet lowered
//
void Llvm::recordFieldObjects(GenTreeIndir* indirNode)
{
    GenTree*  baseAddr;
    FieldSeq* fieldSeq;
    ssize_t   offset;
    if (!indirNode->Addr()->IsFieldAddr(_compiler, &baseAddr, &fieldSeq, &offset))
    {
        return;
    }

    CORINFO_FIELD_HANDLE field = fieldSeq->GetFieldHandle();
    CORINFO_CLASS_HANDLE fieldClass;
    if (indirNode->OperIs(GT_IND) && indirNode->TypeIs(TYP_REF) && (offset == 0) &&
        (m_info->compCompHnd->getFieldType(field, &fieldClass) == CORINFO_TYPE_CLASS))
    {
        recordLoadedObject(indirNode, fieldClass);
    }
    if (!fieldSeq->IsStaticField() && baseAddr->OperIs(GT_IND))
    {
        recordLoadedObject(baseAddr, m_info->compCompHnd->getFieldClass(field));
    }
}

//------------------------------------------------------------------------
// recordLoadedObject: Record the static type of a loaded object reference.
//
// Arguments:
//    loadNode - The "GT_IND" node that loads the reference
//    objClass - The class of the object if the reference is not null
//
void Llvm::recordLoadedObject(GenTree* loadNode, CORINFO_CLASS_HANDLE objClass)
{
    assert(loadNode->OperIs(GT_IND));
    unsigned objSize   = getObjectSizeBound(objClass);
    unsigned knownSize = 0;
    if (!m_loadedObjectSizes.Lookup(loadNode, &knownSize) || (knownSize < objSize))
    {
        m_loadedObjectSizes.Set(loadNode, objSize, decltype(m_loadedObjectSizes)::Overwrite);
    }
}

//------------------------------------------------------------------------
// lowerIndirAlignment: Mark an indirection at a misaligned offset as unaligned.
//
// LLVM assumes loads and stores are naturally aligned unless told otherwise.
// Fields of "Pack=1" structs accessed through a byref or on the heap are
// imported as plain indirections, without "GTF_IND_UNALIGNED". As in the
// ARM check in "fgMorphFinalizeIndir", the base address is assumed to be
// aligned and only the constant offset is checked.
// TODO-LLVM: Track the base alignment for byrefs into arrays of packed structs.
//
// The offset is still visible here: "gtSetEvalOrder" marks the address of an
// indirection with "GTF_ADDRMODE_NO_CSE", so neither CSE nor loop hoisting
// moves it into a temp.
//
// Arguments:
//    indir - The indirection
//
void Llvm::lowerIndirAlignment(GenTreeIndir* indir)
{
    if (!indir->OperIs(GT_IND, GT_STOREIND) || indir->TypeIs(TYP_STRUCT) || indir->IsUnaligned())
    {
        return;
    }

    GenTree* addr = indir->Addr();
    target_ssize_t offset;
    _compiler->gtPeelOffsets(&addr, &offset);

    // The address of a field of a local, e. g. of a "Pack=1" struct, carries its offset in the node.
    if (addr->OperIs(GT_LCL_ADDR))
    {
        offset += addr->AsLclVarCommon()->GetLclOffs();
    }

    unsigned accessSize = genTypeSize(indir);
    if (((offset % accessSize) != 0) ||
        (addr->IsCnsIntOrI() && ((addr->AsIntConCommon()->IconValue() % accessSize) != 0)))
    {
        indir->gtFlags |= GTF_IND_UNALIGNED;
    }
}

void Llvm::lowerStoreBlk(GenTreeBlk* storeBlkNode)
{
    assert(storeBlkNode->OperIs(GT_STORE_BLK));

    GenTree* src = storeBlkNode->Data();

    if (storeBlkNode->OperIsCopyBlkOp())
    {
        storeBlkNode->SetLayout(src->GetLayout(_compiler));
    }
    else
    {
        src->SetContained();
    }

    lowerIndir(storeBlkNode);
}

// TODO-LLVM: Almost a direct copy from lower.cpp which is not included for Wasm. Remove once lower.cpp is shared. See issue #398.
//------------------------------------------------------------------------
// LowerArrLength: lower an array length
//
// Arguments:
//    node - the array length node we are lowering.
//
// Notes:
//    If base array is nullptr, this effectively
//    turns into a nullcheck.
//
void Llvm::lowerArrLength(GenTreeArrCommon* node)
{
    GenTree* const arr       = node->ArrRef();
    int            lenOffset = 0;

    switch (node->OperGet())
    {
        case GT_ARR_LENGTH:
        {
            lenOffset = node->AsArrLen()->ArrLenOffset();
            noway_assert(lenOffset == OFFSETOF__CORINFO_Array__length ||
                         lenOffset == OFFSETOF__CORINFO_String__stringLen);
            break;
        }

        case GT_MDARR_LENGTH:
            lenOffset = (int)_compiler->eeGetMDArrayLengthOffset(node->AsMDArr()->Rank(), node->AsMDArr()->Dim());
            break;

        case GT_MDARR_LOWER_BOUND:
            lenOffset = (int)_compiler->eeGetMDArrayLowerBoundOffset(node->AsMDArr()->Rank(), node->AsMDArr()->Dim());
            break;

        default:
            unreached();
    }

    // Create the expression `*(array_addr + lenOffset)`

    GenTree* addr;
    noway_assert(arr->gtNext == node);

    if ((arr->gtOper == GT_CNS_INT) && (arr->AsIntCon()->IconValue() == 0))
    {
        // If the array is NULL, then we should get a NULL reference
        // exception when computing its length.  We need to maintain
        // an invariant where there is no sum of two constants node, so
        // let's simply return an indirection of NULL.

        addr = arr;
    }
    else
    {
        // TODO-LLVM-CQ: use LEAs here.
        GenTree* con = _compiler->gtNewIconNode(lenOffset, TYP_I_IMPL);
        addr         = _compiler->gtNewOperNode(GT_ADD, TYP_BYREF, arr, con);

        CurrentRange().InsertAfter(arr, con, addr);
    }

    // Change to a GT_IND.
    bool isLength = node->OperIs(GT_ARR_LENGTH, GT_MDARR_LENGTH);
    node->ChangeOper(GT_IND);
    GenTreeIndir* indirNode = node->AsIndir();
    // Codegen marks the load of a length with its range. An array access also checks for null explicitly, see
    // "tryEmitFaultingLoad".
    m_arrayLengthLoads.Set(indirNode, isLength);
    indirNode->Addr()       = addr;
    lowerIndir(indirNode);
}

void Llvm::lowerReturn(GenTreeUnOp* retNode)
{
    m_anyReturnsViaLowering = true;

    if (retNode->TypeIs(TYP_VOID))
    {
        // Nothing to do.
        return;
    }

    GenTree* retVal = retNode->gtGetOp1();
    LIR::Use retValUse(CurrentRange(), &retNode->gtOp1, retNode);
    ClassLayout* layout =
        retNode->TypeIs(TYP_STRUCT) ? _compiler->typGetObjLayout(m_info->compMethodInfo->args.retTypeClass) : nullptr;
    if (retNode->TypeIs(TYP_STRUCT) && retVal->TypeIs(TYP_STRUCT))
    {
        normalizeStructUse(retValUse, layout);
    }

    // TODO-LLVM: remove once morph normalizes return types. See issue #403.
    // Morph can create pretty much any type mismatch here (struct <-> primitive, primitive <-> struct, etc).
    // Fix these by spilling to a temporary (we could do better but it is not worth it, upstream will get rid
    // of the important cases). Exclude zero-init-ed structs (codegen supports them directly).
    bool isStructZero = retNode->TypeIs(TYP_STRUCT) && retVal->IsIntegralConst(0);
    if ((retNode->TypeGet() != genActualType(retVal)) && !isStructZero)
    {
        retValUse.ReplaceWithLclVar(_compiler);

        GenTreeLclVar* lclVarNode = retValUse.Def()->AsLclVar();
        _compiler->lvaGetDesc(lclVarNode)->lvHasLocalAddr = true;

        lclVarNode->SetOper(GT_LCL_FLD);
        lclVarNode->ChangeType(m_info->compRetType);
        if (layout != nullptr)
        {
            lclVarNode->AsLclFld()->SetLayout(layout);
        }
    }
}

//------------------------------------------------------------------------
// lowerReturnSuspend: Lower a GT_RETURN_SUSPEND by making it a terminator.
//
// TODO-LLVM: mirror of the upstream lowering, kept in sync by hand; remove once lower.cpp is shared. See issue #398.
// Mirrors "Lowering::LowerReturnSuspend". The async transformation can leave
// the suspension in a block that is not (yet) a BBJ_RETURN one, with dead
// code after it.
//
// Arguments:
//    retNode - The GT_RETURN_SUSPEND node
//
void Llvm::lowerReturnSuspend(GenTreeUnOp* retNode)
{
    assert(retNode->OperIs(GT_RETURN_SUSPEND) && retNode->gtGetOp1()->TypeIs(TYP_REF));
    m_anyReturnsViaLowering = true;

    LIR::Range& blockRange = CurrentRange();
    while (blockRange.LastNode() != retNode)
    {
        blockRange.Remove(blockRange.LastNode(), /* markOperandsUnused */ true);
    }

    BasicBlock* block = CurrentBlock();
    if (!block->KindIs(BBJ_RETURN))
    {
        for (BasicBlock* succBlock : block->Succs())
        {
            _compiler->fgRemoveAllRefPreds(succBlock, block);
        }

        block->SetKindAndTargetEdge(BBJ_RETURN);
        _compiler->fgInvalidateDfsTree();
    }
}

void Llvm::lowerVirtualStubCall(GenTreeCall* callNode)
{
    assert(callNode->IsVirtualStub() && !callNode->NeedsNullCheck());
    //
    // We transform:
    //  Call(SS, pCell, @this, args...)
    // Into:
    //  delegate* pTarget = ResolveTarget(SS, @this, pCell)
    //  pTarget(SS, @this, args...)
    //
    LIR::Use thisArgUse(CurrentRange(), &callNode->gtArgs.GetThisArg()->EarlyNodeRef(), callNode);
    unsigned thisArgLclNum = representAsLclVar(thisArgUse);
    GenTree* thisForStub = _compiler->gtNewLclvNode(thisArgLclNum, TYP_REF);
    CurrentRange().InsertBefore(callNode, thisForStub);

    CallArg* cellArg = callNode->gtArgs.FindWellKnownArg(WellKnownArg::VirtualStubCell);
    callNode->gtArgs.Remove(cellArg);

    GenTreeCall* stubCall = _compiler->gtNewHelperCallNode(
        CORINFO_HELP_LLVM_RESOLVE_INTERFACE_CALL_TARGET, TYP_I_IMPL, thisForStub, cellArg->GetNode());
    CurrentRange().InsertBefore(callNode, stubCall);

    // This call could be indirect (in case this is shared code and the cell address needed to be resolved dynamically).
    // Discard the now-not-needed address in that case.
    if (callNode->gtCallType == CT_INDIRECT)
    {
        GenTree* addr = callNode->gtControlExpr;
        if (addr->OperIs(GT_LCL_VAR))
        {
            CurrentRange().Remove(addr);
        }
        else
        {
            addr->SetUnusedValue();
        }
    }

    // Finally, retarget our call. It is no longer VSD.
    callNode->gtCallType = CT_INDIRECT;
    callNode->gtControlExpr = stubCall;
    callNode->gtStubCallStubAddr = nullptr;
    callNode->gtCallCookie = nullptr;
    callNode->gtFlags &= ~GTF_CALL_VIRT_STUB;
    callNode->gtCallMoreFlags &= ~GTF_CALL_M_VIRTSTUB_REL_INDIRECT;

    // Lower the newly introduced stub call.
    lowerNode(stubCall);
}

void Llvm::insertNullCheckForCall(GenTreeCall* callNode)
{
    assert(callNode->gtArgs.HasThisPointer());

    CallArg* thisArg = callNode->gtArgs.GetThisArg();
    if (_compiler->fgAddrCouldBeNull(thisArg->GetNode()))
    {
        LIR::Use thisArgUse(CurrentRange(), &thisArg->EarlyNodeRef(), callNode);
        unsigned thisArgLclNum = representAsLclVar(thisArgUse);

        GenTree* thisArgNode = _compiler->gtNewLclvNode(thisArgLclNum, _compiler->lvaGetDesc(thisArgLclNum)->TypeGet());
        GenTree* thisArgNullCheck = _compiler->gtNewNullCheck(thisArgNode);
        CurrentRange().InsertBefore(callNode, thisArgNode, thisArgNullCheck);

        lowerIndir(thisArgNullCheck->AsIndir());
    }

    callNode->gtFlags &= ~GTF_CALL_NULLCHECK;
}

void Llvm::lowerDelegateInvoke(GenTreeCall* callNode)
{
    // TODO-LLVM: copy of the upstream lowering, kept in sync by hand; remove once lower.cpp is shared. See issue #398.
    // Copy of the corresponding "Lower::LowerDelegateInvoke".
    assert(callNode->IsDelegateInvoke());

    // We're going to use the 'this' expression multiple times, so make a local to copy it.
    LIR::Use thisArgUse(CurrentRange(), &callNode->gtArgs.GetThisArg()->EarlyNodeRef(), callNode);
    unsigned delegateThisLclNum = representAsLclVar(thisArgUse);

    CORINFO_EE_INFO* eeInfo = _compiler->eeGetEEInfo();

    // Replace original expression feeding into "this" with [originalThis + offsetOfDelegateInstance].
    GenTree* delegateThis = thisArgUse.Def();
    GenTree* targetThisOffet = _compiler->gtNewIconNode(eeInfo->offsetOfDelegateInstance, TYP_I_IMPL);
    GenTree* targetThisAddr = _compiler->gtNewOperNode(GT_ADD, TYP_BYREF, delegateThis, targetThisOffet);
    GenTree* targetThis = _compiler->gtNewIndir(TYP_REF, targetThisAddr);

    // Insert the new nodes just before the call. This is important to prevent the target "this" from being
    // moved by the GC while arguments after the original "this" are being evaluated.
    CurrentRange().InsertBefore(callNode, targetThisOffet, targetThisAddr, targetThis);
    thisArgUse.ReplaceWith(targetThis);

    // This indirection will null-check the original "this".
    assert(!callNode->NeedsNullCheck());
    lowerIndir(targetThis->AsIndir());

    // The new control target is [originalThis + firstTgtOffs].
    delegateThis = _compiler->gtNewLclvNode(delegateThisLclNum, TYP_REF);
    GenTree* callTargetOffset = _compiler->gtNewIconNode(eeInfo->offsetOfDelegateFirstTarget, TYP_I_IMPL);
    GenTree* callTargetAddr = _compiler->gtNewOperNode(GT_ADD, TYP_BYREF, delegateThis, callTargetOffset);
    GenTree* callTarget = _compiler->gtNewIndir(TYP_I_IMPL, callTargetAddr, GTF_IND_NONFAULTING);
    callTarget->gtFlags |= GTF_ORDER_SIDEEFF;

    CurrentRange().InsertBefore(callNode, delegateThis, callTargetOffset, callTargetAddr, callTarget);
    callNode->gtControlExpr = callTarget;

    lowerIndir(callTarget->AsIndir());
}

void Llvm::lowerUnmanagedCall(GenTreeCall* callNode)
{
    assert(callNode->IsUnmanaged());

    // Insert the GC transitions if required. TODO-LLVM-CQ: batch these if there are no safe points between
    // two or more consecutive PI calls.
    if (!callNode->IsSuppressGCTransition())
    {
        // TODO-LLVM-Upstream: don't allocate lvaInlinedPInvokeFrameVar (its size is zero).
        assert(_compiler->opts.ShouldUsePInvokeHelpers()); // No inline transition support yet.
        assert(_compiler->lvaInlinedPInvokeFrameVar != BAD_VAR_NUM);

        // Insert CORINFO_HELP_JIT_PINVOKE_BEGIN.
        GenTreeCall* helperCall = _compiler->gtNewHelperCallNode(CORINFO_HELP_JIT_PINVOKE_BEGIN, TYP_VOID);
        CurrentRange().InsertBefore(callNode, helperCall);
        lowerNode(helperCall);

        // Insert CORINFO_HELP_JIT_PINVOKE_END. No need to explicitly lower the call/local address as the
        // normal lowering loop will pick them up.
        helperCall = _compiler->gtNewHelperCallNode(CORINFO_HELP_JIT_PINVOKE_END, TYP_VOID);
        CurrentRange().InsertAfter(callNode, helperCall);
    }

    if (callNode->gtCallType != CT_INDIRECT)
    {
        // The managed shape of a variadic P/Invoke is fixed per call site. Only the
        // final native signature (createFunctionTypeForCall) uses an ellipsis.
        assert((callNode->gtCallType == CT_USER_FUNC) && !callNode->IsVarargs());
        if (GetExternalMethodAddress(callNode->gtCallMethHnd, &callNode->gtEntryPoint))
        {
            m_hostImportCalls.Set(callNode, true);
        }
    }
}

//------------------------------------------------------------------------
// lowerCallToShadowStack: Initialize AbiInfo for signature building.
//
void Llvm::lowerCallToShadowStack(GenTreeCall* callNode)
{
    const HelperFuncInfo* helperInfo = nullptr;
    if (callNode->IsHelperCall())
    {
        helperInfo = &getHelperFuncInfo(_compiler->eeGetHelperNum(callNode->gtCallMethHnd));
    }

    CORINFO_SIG_INFO calleeSig = {};
    CORINFO_ARG_LIST_HANDLE calleeSigArg = nullptr;
    unsigned calleeSigUserArgIdx = 0;
    bool haveCalleeSig = false;
    unsigned userArgIdx = 0;
    int sigArgIdx = 0;
    for (CallArg& callArg : callNode->gtArgs.Args())
    {
        GenTree* argNode = callArg.GetNode();
        CorInfoType argSigType;
        CORINFO_CLASS_HANDLE argSigClass;
        if (helperInfo == nullptr)
        {
            if (callArg.GetWellKnownArg() == WellKnownArg::ThisPointer)
            {
                argSigType = argNode->TypeIs(TYP_REF) ? CORINFO_TYPE_CLASS : CORINFO_TYPE_BYREF;
            }
            else if ((callArg.GetWellKnownArg() == WellKnownArg::InstParam) ||
                     (callArg.GetWellKnownArg() == WellKnownArg::RetBuffer))
            {
                argSigType = CORINFO_TYPE_PTR;
            }
            else if (callArg.GetSignatureCorInfoType() != CORINFO_TYPE_UNDEF)
            {
                argSigType = callArg.GetSignatureCorInfoType();
            }
            else if (varTypeIsSIMD(callArg.GetSignatureType()))
            {
                // Calls created by the rationalizer from hardware intrinsics only have the "var_types" signature.
                argSigType = CORINFO_TYPE_VALUECLASS;
            }
            else if ((callArg.GetWellKnownArg() == WellKnownArg::None) && !varTypeIsStruct(callArg.GetSignatureType()) &&
                     (callNode->gtCallType == CT_USER_FUNC))
            {
                // Calls imported from IL carry the precise type of each primitive argument. The calls the Jit
                // synthesizes (the async transformation does this for its helpers) only have the "var_types" of
                // their arguments, which tell neither pointers from native integers nor "bool" from "int". Take
                // the types from the callee's signature.
                if (!haveCalleeSig)
                {
                    m_info->compCompHnd->getMethodSig(callNode->gtCallMethHnd, &calleeSig);
                    calleeSigArg = calleeSig.args;
                    haveCalleeSig = true;
                }

                // The callee's parameters are the user arguments of the call, in order.
                noway_assert(calleeSigUserArgIdx <= userArgIdx);
                for (; calleeSigUserArgIdx < userArgIdx; calleeSigUserArgIdx++)
                {
                    calleeSigArg = m_info->compCompHnd->getArgNext(calleeSigArg);
                }
                if (userArgIdx >= calleeSig.numArgs)
                {
                    NO_WAY("A synthesized call passes more arguments than its callee takes");
                }

                CORINFO_CLASS_HANDLE sigArgClass;
                argSigType = strip(m_info->compCompHnd->getArgType(&calleeSig, calleeSigArg, &sigArgClass));
                var_types sigArgType = genActualType(JITtype2varType(argSigType));
                var_types argType = genActualType(callArg.GetSignatureType());
                if ((sigArgType != argType) && !(varTypeIsI(sigArgType) && varTypeIsI(argType)))
                {
                    NO_WAY("A synthesized call passes an argument of the wrong type");
                }
            }
            else if ((callNode->gtCallType == CT_INDIRECT) && (callArg.GetSignatureType() == TYP_I_IMPL))
            {
                // The indirect calls the Jit synthesizes, such as the slow path of an inlined thread static access,
                // only have the "var_types" of their arguments. Their native integers are addresses.
                argSigType = CORINFO_TYPE_PTR;
            }
            else
            {
                assert(callArg.GetSignatureType() != TYP_I_IMPL);
                argSigType = toCorInfoType(callArg.GetSignatureType());
            }

            argSigClass = callArg.GetSignatureClassHandle();
        }
        else
        {
            argSigType = helperInfo->GetSigArgType(sigArgIdx);
            argSigClass = helperInfo->GetSigArgClass(_compiler, sigArgIdx);
        }

        if (argNode->TypeIs(TYP_STRUCT))
        {
            LIR::Use argNodeUse(CurrentRange(), &callArg.EarlyNodeRef(), callNode);
            argNode = normalizeStructUse(argNodeUse, _compiler->typGetObjLayout(argSigClass));
        }

        CorInfoType argType = getLlvmArgTypeForArg(argSigType, argSigClass, nullptr, callNode->GetUnmanagedCallConv());
        callArg.AbiInfo.IsPointer = argType == CORINFO_TYPE_PTR;
        callArg.AbiInfo.ArgType = JITtype2varType(argType);

        if (callArg.GetWellKnownArg() == WellKnownArg::None)
        {
            userArgIdx++;
        }
        sigArgIdx++;
    }

    if (haveCalleeSig && (userArgIdx != calleeSig.numArgs))
    {
        NO_WAY("A synthesized call does not pass every parameter of its callee");
    }
}

//------------------------------------------------------------------------
// hasCalleeReturnType: Get the return type of a call from its callee's signature.
//
// Arguments:
//    callNode   - A user call without a signature return type
//    pRetType   - [out] The return type from the callee's signature
//
// Return Value:
//    Whether the signature describes the value the call produces. It does not
//    always: the allocating "String" constructors return the new string while
//    their signature says "void".
//
bool Llvm::hasCalleeReturnType(GenTreeCall* callNode, CorInfoType* pRetType)
{
    CORINFO_SIG_INFO calleeSig;
    m_info->compCompHnd->getMethodSig(callNode->gtCallMethHnd, &calleeSig);

    var_types sigRetType = genActualType(JITtype2varType(calleeSig.retType));
    var_types retType = genActualType(callNode->TypeGet());
    if ((sigRetType != retType) && !(varTypeIsI(sigRetType) && varTypeIsI(retType)))
    {
        return false;
    }

    *pRetType = calleeSig.retType;
    return true;
}

// Assigns "callNode->gtCorInfoType". After this method, "gtCorInfoType" switches meaning from
// "the signature return type" to "the ABI return type".
//
void Llvm::lowerCallReturn(GenTreeCall* callNode)
{
    CorInfoType sigRetType;
    if (callNode->IsHelperCall())
    {
        sigRetType = getHelperFuncInfo(callNode->GetHelperNum()).GetSigReturnType();
    }
    else if (callNode->gtCorInfoType == CORINFO_TYPE_UNDEF)
    {
        // As with the arguments, the calls the Jit synthesizes only have the "var_types" of their results, so the
        // precise type comes from the callee's signature where that describes the result.
        if (varTypeIsStruct(callNode) || (callNode->gtCallType != CT_USER_FUNC) ||
            !hasCalleeReturnType(callNode, &sigRetType))
        {
            assert(callNode->TypeGet() != TYP_I_IMPL);
            sigRetType = toCorInfoType(callNode->TypeGet());
        }
    }
    else
    {
        sigRetType = callNode->gtCorInfoType;
    }

    callNode->gtCorInfoType = getLlvmReturnType(sigRetType, callNode->gtRetClsHnd, nullptr, callNode->GetUnmanagedCallConv());
}

void Llvm::lowerAddressToAddressMode(GenTreeIndir* indir)
{
    GenTree* addr = indir->Addr();
    if (!addr->OperIs(GT_ADD))
    {
        return;
    }

    // Transform this addition into a LEA if possible. This will help us do two things:
    //  1. Null-check using a straight comparison with "null".
    //  2. Generate an inbounds GEP, allowing for the folding of address computation into the load/store.
    //
    GenTree* baseAddr = addr;
    FieldSeq* fieldSeq = nullptr;
    target_size_t offset = 0;
    ArrayStack<GenTree*> addrModeNodes(_compiler->getAllocator(CMK_Codegen));
    while (baseAddr->OperIs(GT_ADD) && !baseAddr->gtOverflow())
    {
        GenTree* offsetNode = baseAddr->gtGetOp2();
        if (!offsetNode->IsCnsIntOrI() || offsetNode->IsIconHandle())
        {
            break;
        }

        target_size_t newOffset = offset + static_cast<target_size_t>(offsetNode->AsIntCon()->IconValue());
        if (_compiler->fgIsBigOffset(newOffset))
        {
            break;
        }

        addrModeNodes.Push(offsetNode);
        addrModeNodes.Push(baseAddr);

        baseAddr = baseAddr->gtGetOp1();
        fieldSeq = offsetNode->AsIntCon()->GetFieldSeq();
        offset = newOffset;

        // If we have found a field sequence, abort, since the offset it contains is relative to this exact "baseAddr".
        if (fieldSeq != nullptr)
        {
            break;
        }
    }

    if (addr == baseAddr)
    {
        return;
    }

    JITDUMP("Converting [%06u] into LEA([%06u], %zu): ", Compiler::dspTreeID(addr), Compiler::dspTreeID(baseAddr),
            (size_t)offset);

    // Invariant access can be assumed to be in bounds by construction.
    if (!indir->IsInvariantLoad() && !isAddressInBounds(baseAddr, fieldSeq, offset))
    {
        JITDUMP("no, not in bounds\n");
        return;
    }

    // TODO-LLVM-CQ: there are two types of LEAs: those we **must** contain because they depend on the null checking
    // to be in bounds, and those where the base is known to not be null. We could form the latter kind independently
    // from indirection lowering.
    if (!isInvariantInRange(addrModeNodes.Top(), indir))
    {
        JITDUMP("no, not containable\n");
        return;
    }

    addr->ChangeOper(GT_LEA);
    addr->AsAddrMode()->SetBase(baseAddr);
    addr->AsAddrMode()->SetIndex(nullptr);
    addr->AsAddrMode()->SetScale(0);
    addr->AsAddrMode()->SetOffset(static_cast<unsigned>(offset));
    addr->AsAddrMode()->SetContained();
    JITDUMP("\n");
    DISPNODE(addr);

    // Remove all of the nodes that contributed to this address mode from LIR.
    while (!addrModeNodes.Empty())
    {
        GenTree* node = addrModeNodes.Pop();
        if (node != addr)
        {
            CurrentRange().Remove(node);
        }
    }
}

//------------------------------------------------------------------------
// isAddressInBounds: Can this address computation be marked "in bounds"?
//
// The definition of "in bounds" here is the same as LLVM's, i. e.:
//  1. "addr" points to an allocated object.
//  2. "addr" + "offset" points to that same object, or one past its end.
// Notably, here we assume that the caller ensured "addr" cannot be null.
//
// Arguments:
//    addr     - The base address
//    fieldSeq - The field sequence associated with "offset"
//    offset   - Offset to be added to "addr"
//
// Return Value:
//    Whether "addr" + "offset" can be considered "in bounds".
//
bool Llvm::isAddressInBounds(GenTree* addr, FieldSeq* fieldSeq, target_size_t offset)
{
    // Static fields as well as instance fields on objects.
    if (fieldSeq != nullptr)
    {
        assert(fieldSeq->GetKind() != FieldSeq::FieldKind::SimpleStaticKnownAddress);
        target_size_t fieldAccessOffset = offset - static_cast<target_size_t>(fieldSeq->GetOffset());
        if (fieldAccessOffset == 0)
        {
            // Throughput: no need to check the field size if we are accessing it at zero offset.
            return true;
        }

        CORINFO_CLASS_HANDLE fieldStructType;
        CorInfoType fieldType = m_info->compCompHnd->getFieldType(fieldSeq->GetFieldHandle(), &fieldStructType);
        target_size_t fieldSize = (fieldType == CORINFO_TYPE_VALUECLASS)
                                      ? m_info->compCompHnd->getClassSize(fieldStructType)
                                      : genTypeSize(genActualType(JITtype2varType(fieldType)));

        // Note the "<=" that allows one-past-the-end access.
        return fieldAccessOffset <= fieldSize;
    }

    if (addr->TypeIs(TYP_REF))
    {
        // Here we are primarily concerned with array access.
        return offset <= getObjectSizeBound(addr);
    }

    if (addr->OperIs(GT_LCL_VAR))
    {
        unsigned lclNum = addr->AsLclVar()->GetLclNum();
        if (lclNum == m_info->compRetBuffArg)
        {
            // Access to the return buffer is always generated by the compiler.
            assert(offset < m_info->compCompHnd->getClassSize(m_info->compMethodInfo->args.retTypeClass));
            return true;
        }
        if (lclNum == static_cast<unsigned>(m_info->compTypeCtxtArg))
        {
            // Same as above, except the context argument cannot be null.
            return true;
        }

        if (_compiler->lvaIsImplicitByRefLocal(lclNum))
        {
            // Implicit byrefs can be accessed by the user so we must validate the offset.
            return offset <= _compiler->lvaGetDesc(lclNum)->GetLayout()->GetSize();
        }
    }

    // TODO-LLVM-CQ: VTable access.
    return false;
}

//------------------------------------------------------------------------
// getObjectSizeBound: Get the uppermost estimate for an object's size.
//
// Arguments:
//    obj - Node representing the object in question
//
// Return Value:
//    The number of bytes of this object, counting starting from (and
//    including) the VTable pointer, that is known to be allocated.
//
unsigned Llvm::getObjectSizeBound(GenTree* obj)
{
    assert(obj->TypeIs(TYP_REF));

    // TODO-LLVM-CQ: improve this estimate using "gtGetClassHandle".
    return MIN_HEAP_OBJ_SIZE;
}

//------------------------------------------------------------------------
// getObjectSizeBound: Get the least size of the objects of a class.
//
// Arguments:
//    objClass - The class
//
// Return Value:
//    The number of bytes, counted like above, that any object of this class
//    or of a class derived from it has.
//
unsigned Llvm::getObjectSizeBound(CORINFO_CLASS_HANDLE objClass)
{
    unsigned objSize = (objClass != NO_CLASS_HANDLE) ? static_cast<unsigned>(GetObjectSizeBound(objClass)) : 0;
    return max(MIN_HEAP_OBJ_SIZE, objSize);
}

//------------------------------------------------------------------------
// normalizeStructUse: Retype "node" to have the exact type of "layout".
//
// LLVM has a strict constraint on uses and users of structs: they must
// have the exact same type, while IR only requires "layout compatibility".
// So in lowering we retype uses (and users) to match LLVM's expectations.
//
// Arguments:
//    use    - Use of the struct node to retype
//    layout - The target layout
//
// Return Value:
//    The retyped node.
//
GenTree* Llvm::normalizeStructUse(LIR::Use& use, ClassLayout* layout)
{
    GenTree* node = use.Def();
    assert(node->TypeIs(TYP_STRUCT)); // Note on SIMD: we will support it in codegen via bitcasts.

    ClassLayout* useLayout = node->GetLayout(_compiler);

    if ((useLayout != layout) && (getLlvmTypeForStruct(useLayout) != getLlvmTypeForStruct(layout)))
    {
        switch (node->OperGet())
        {
            case GT_BLK:
                node->AsBlk()->SetLayout(layout);
                break;

            case GT_LCL_FLD:
                node->AsLclFld()->SetLayout(layout);
                break;

            case GT_CALL:
                use.ReplaceWithLclVar(_compiler);
                node = use.Def();
                FALLTHROUGH;

            case GT_LCL_VAR:
                node->SetOper(GT_LCL_FLD);
                node->AsLclFld()->SetLayout(layout);
                _compiler->lvaGetDesc(node->AsLclFld())->lvHasLocalAddr = true;
                break;

            default:
                unreached();
        }
    }

    return node;
}

unsigned Llvm::representAsLclVar(LIR::Use& use)
{
    GenTree* node = use.Def();
    if (node->OperIs(GT_LCL_VAR))
    {
        return node->AsLclVar()->GetLclNum();
    }

    return use.ReplaceWithLclVar(_compiler);
}

//------------------------------------------------------------------------
// createAddrModeNode: Create an address mode node.
//
// Note that LEAs as used in this backend correspond to "inbounds" GEPs
// and so have additional semantic restrictions - see "buildAddrMode".
//
// Arguments:
//    base   - The base address
//    offset - The offset
//
// Return Value:
//    The new GT_LEA node.
//
GenTreeAddrMode* Llvm::createAddrModeNode(GenTree* base, unsigned offset)
{
    return new (_compiler, GT_LEA)
        GenTreeAddrMode(varTypeIsGC(base) ? TYP_BYREF : TYP_I_IMPL, base, nullptr, 0, offset);
}

void Llvm::lowerCollectOptimizationFacts(GenTree* node)
{
    if (_compiler->opts.OptimizationDisabled())
    {
        return;
    }

    if (computeVirtualUnwindabilityFact())
    {
        if (m_anyVirtuallyUnwindableCalleesViaLowering == BooleanFact::Unknown)
        {
            // The base assumption for this boolean fact is that there are no virtually unwindable calls.
            m_anyVirtuallyUnwindableCalleesViaLowering = BooleanFact::False;
        }
        if ((m_anyVirtuallyUnwindableCalleesViaLowering != BooleanFact::True) && mayVirtuallyUnwind(node))
        {
            m_anyVirtuallyUnwindableCalleesViaLowering = BooleanFact::True;
        }
    }
}

//------------------------------------------------------------------------
// isInvariantInRange: Check if a node is invariant in the specified range. In
// other words, can 'node' be moved to right before 'endExclusive' without its
// computation changing values?
//
// Arguments:
//    node         -  The node.
//    endExclusive -  The exclusive end of the range to check invariance for.
//
// Returns:
//    True if 'node' can be evaluated at any point between its current
//    location and 'endExclusive' without giving a different result; otherwise
//    false.
//
// Notes:
//    (Almost) exact copy of Lowering::IsInvariantInRange.
// TODO-LLVM: kept in sync by hand; remove once lower.cpp is shared. See issue #398.
//
bool Llvm::isInvariantInRange(GenTree* node, GenTree* endExclusive)
{
    assert((node != nullptr) && (endExclusive != nullptr));

    // Quick early-out for unary cases
    //
    if (node->gtNext == endExclusive)
    {
        return true;
    }

    m_scratchSideEffects.Clear();
    m_scratchSideEffects.AddNode(_compiler, node);

    for (GenTree* cur = node->gtNext; cur != endExclusive; cur = cur->gtNext)
    {
        assert((cur != nullptr) && "Expected first node to precede end node");
        const bool strict = true;
        if (m_scratchSideEffects.InterferesWith(_compiler, cur, strict))
        {
            return false;
        }
    }

    return true;
}

void Llvm::lowerDissolveDependentlyPromotedLocals()
{
    // We have now rewritten all references to dependently promoted fields to reference the parent instead.
    // Drop the annotations such that the subsequent SSA pass will only produce normal (non-composite) names.
    //
    for (unsigned lclNum = 0; lclNum < _compiler->lvaCount; lclNum++)
    {
        if (_compiler->lvaGetPromotionType(lclNum) == Compiler::PROMOTION_TYPE_DEPENDENT)
        {
            dissolvePromotedLocal(lclNum);
        }
    }
}

void Llvm::dissolvePromotedLocal(unsigned lclNum)
{
    LclVarDsc* varDsc = _compiler->lvaGetDesc(lclNum);
    assert(varDsc->lvPromoted);

    for (unsigned index = 0; index < varDsc->lvFieldCnt; index++)
    {
        LclVarDsc* fieldVarDsc = _compiler->lvaGetDesc(varDsc->lvFieldLclStart + index);

        fieldVarDsc->lvIsStructField = false;
        fieldVarDsc->lvParentLcl = BAD_VAR_NUM;
        fieldVarDsc->lvIsParam = false;
    }

    varDsc->lvPromoted = false;
    varDsc->lvFieldLclStart = BAD_VAR_NUM;
    varDsc->lvFieldCnt = 0;
}

bool Llvm::isFirstBlockCanonical()
{
    // Note this must use conditions at least as broad as "SsaBuilder::SetupBBRoot".
    BasicBlock* block = _compiler->fgFirstBB;
    return !block->hasTryIndex() && (block->bbPreds == nullptr);
}

GenTree* Llvm::lowerAndInsertIntoFirstBlock(LIR::Range&& range, GenTree* insertAfter)
{
    assert(isFirstBlockCanonical());
    lowerRange(_compiler->fgFirstBB, range);

    GenTree* lastNode = range.LastNode();
    if (!range.IsEmpty())
    {
        LIR::AsRange(_compiler->fgFirstBB).InsertAfter(insertAfter, std::move(range));
    }
    return lastNode;
}

//------------------------------------------------------------------------
// AddVirtualUnwindFrame: Add "virtually unwindable" frame state.
//
// The first pass of exception handling needs to traverse the currently
// active stack of possible catch handlers without unwinding the native
// or shadow stack. We accomplish this by adding explicitly linked frames
// and maintaining "unwind index" representing the active protected region
// throughout execution of methods with catch handlers.
//
// To determine which blocks need the unwind index, we walk over the IR,
// recording where exceptions may be thrown. Then, when optimizing, we
// partition the graph into "unwind index groups" - areas where the unwind
// index will have the same value, and which have a well-defined set of
// entrypoints. Consider, for example:
//
//  BB01 (T0) -> BB02 (T0) --> BB03 (T1) -> BB05 (NO) --> BB06 (ZR)
//                         \-> BB04 (ZR) -/           \-> BB07 (ZR)
//
// We start with BB01. It has no predecessors and gets a new group (G0).
// This is an entry block to this group. We continue with BB02. It has only
// one predecessor - BB01, which has the same unwind index requirement so
// we put it into the same group. Next up are BB03 and BB04. Both cannot
// be placed into G0 as they need different unwind indices, and so will be
// assigned their own groups (G1 and G2). Next up is BB06. It has just one
// predecessor - BB05, which does not need an unwind index. We place both
// BB06 and BB05 into a new group (G3). We process BB05 itself and find
// it has predecessors with conflicting unwind index requirements, so it
// will be the entry block for G3. Finally, we process BB07, which by now
// has a predecessor in a group with the same unwind index as its own, so
// we place BB07 into G3 too. In the end, we will have with 4 block which
// end up defining the unwind index (BB01, BB03, BB04, BB05) - the optimal
// number for this flowgraph.
//
// This grouping algorithm is intended to take advantage of the clustery
// nature of protected regions while remaining fully general.
//
PhaseStatus Llvm::AddVirtualUnwindFrame()
{
    // Always compute the set of filter blocks, for simplicity.
    computeBlocksInFilters();

    if (addVirtualUnwindFrameForExceptionHandling())
    {
        return PhaseStatus::MODIFIED_EVERYTHING;
    }

    if (addTentativePreciseVirtualUnwindFrame())
    {
        return PhaseStatus::MODIFIED_EVERYTHING;
    }

    return PhaseStatus::MODIFIED_NOTHING;
}

bool Llvm::computeVirtualUnwindabilityFact()
{
    assert(_compiler->opts.OptimizationEnabled());
    return m_virtualUnwindModel == CILVUM_Precise;
}

bool Llvm::addTentativePreciseVirtualUnwindFrame()
{
    if (m_virtualUnwindModel != CILVUM_Precise)
    {
        return false;
    }

    bool neededForEH = m_initialUnwindIndex != UNWIND_INDEX_NONE;
    if (m_anyVirtuallyUnwindableCalleesViaLowering == BooleanFact::False)
    {
        JITDUMP("Skipping precise virtual unwind frame insertion: no callees that can virtually unwind\n");
        assert(!neededForEH);
        return false;
    }

    // Frames of methods with line numbers in stack traces record the index of the current call site, which the
    // runtime will use to compute the stack trace IP of the frame.
    bool hasCallSite = IsStackTraceCallSiteTrackingEnabled();

    // struct { [nuint CallSiteIndex,] [nuint UnwindIndex,] void* UnwindInfo }.
    unsigned lclNum = _compiler->lvaGrabTemp(false DEBUGARG("precise virtual unwind frame"));
    LclVarDsc* varDsc = _compiler->lvaGetDesc(lclNum);
    unsigned frameSlotCount = 1 + (neededForEH ? 1 : 0) + (hasCallSite ? 1 : 0);
    if (frameSlotCount > 1)
    {
        _compiler->lvaSetStruct(lclNum, _compiler->typGetBlkLayout(frameSlotCount * TARGET_POINTER_SIZE),
                                /* unsafeValueClsCheck */ false);
    }
    else
    {
        varDsc->lvType = TYP_I_IMPL;
    }
    _compiler->lvaSetVarAddrExposed(lclNum DEBUGARG(AddressExposedReason::EXTERNALLY_VISIBLE_IMPLICITLY));
    varDsc->lvHasExplicitInit = true;

    // We may still decide we don't need this frame after LSSA; don't insert any IR yet.
    assert(m_preciseVirtualUnwindFrameLclNum == BAD_VAR_NUM);
    m_preciseVirtualUnwindFrameLclNum = lclNum;
    m_preciseVirtualUnwindFrameHasCallSite = hasCallSite;
    return true;
}

bool Llvm::addConcretePreciseVirtualUnwindFrame(unsigned computedShadowFrameSize)
{
    assert(m_preciseVirtualUnwindFrameLclNum != BAD_VAR_NUM); // We should have a tentative frame.
    // Native LLVM uses precise frames even with stack traces disabled. EH skips
    // a fixed number of dispatcher frames, including helpers with no GC slots.
    // Methods that cannot virtually unwind were excluded before this point.
    if (m_context->Module.getTargetTriple().isWasm() && (computedShadowFrameSize == 0) &&
        (m_initialUnwindIndex == UNWIND_INDEX_NONE) && !IsVirtualUnwindFrameVisible())
    {
        JITDUMP("Skipping precise virtual unwind frame insertion: hidden frame without shadow state or EH\n");
        LclVarDsc* varDsc = _compiler->lvaGetDesc(m_preciseVirtualUnwindFrameLclNum);
        varDsc->CleanAddressExposed();
        varDsc->setLvRefCnt(0); // Now unused.
        m_preciseVirtualUnwindFrameLclNum = BAD_VAR_NUM;
        m_preciseVirtualUnwindFrameHasCallSite = false;
        return false;
    }
    return true;
}

void Llvm::initializePreciseVirtualUnwindFrame(const uint8_t* gcMap)
{
    unsigned lclNum = m_preciseVirtualUnwindFrameLclNum;
    if (lclNum == BAD_VAR_NUM)
    {
        return; // Nothing to do.
    }

    LIR::Range initRange;
    unsigned unwindInfoFieldOffset = 0;
    if (m_preciseVirtualUnwindFrameHasCallSite)
    {
        // Calls made before the first call site is recorded will be attributed to the method as a whole.
        GenTree* callSiteIndexNode = _compiler->gtNewIconNode(0, TYP_I_IMPL);
        GenTree* callSiteIndexInit = _compiler->gtNewStoreLclFldNode(lclNum, TYP_I_IMPL, 0, callSiteIndexNode);
        initRange.InsertAtEnd(callSiteIndexNode);
        initRange.InsertAtEnd(callSiteIndexInit);
        unwindInfoFieldOffset += TARGET_POINTER_SIZE;
    }
    if (m_initialUnwindIndex != UNWIND_INDEX_NONE) // Do we have an unwind index in this frame?
    {
        GenTree* unwindIndexNode = _compiler->gtNewIconNode(static_cast<int>(m_initialUnwindIndex), TYP_I_IMPL);
        GenTree* unwindIndexInit =
            _compiler->gtNewStoreLclFldNode(lclNum, TYP_I_IMPL, unwindInfoFieldOffset, unwindIndexNode);
        initRange.InsertAtEnd(unwindIndexNode);
        initRange.InsertAtEnd(unwindIndexInit);
        unwindInfoFieldOffset += TARGET_POINTER_SIZE;
    }

    // Now initialize the unwind info.
    unsigned shadowFrameSize = getShadowFrameSize(ROOT_FUNC_IDX);
    assert(shadowFrameSize != 0); // At least this frame is present on the stack.

    int clauseCount = 0;
    CORINFO_LLVM_EH_CLAUSE* pClauses = nullptr;
    if (m_initialUnwindIndex != UNWIND_INDEX_NONE)
    {
        ArrayStack<CORINFO_LLVM_EH_CLAUSE> clauses(_compiler->getAllocator(CMK_Codegen));
        computeExceptionHandlingInfo(clauses);
        clauseCount = clauses.Height();
        pClauses = &clauses.BottomRef();
    }

    unsigned absoluteValue;
    CORINFO_GENERIC_HANDLE unwindInfo = GetPreciseVirtualUnwindInfo(&absoluteValue, shadowFrameSize, pClauses, clauseCount, gcMap);
    GenTreeIntCon* unwindInfoNode;
    if (unwindInfo != nullptr)
    {
        unwindInfoNode = _compiler->gtNewIconHandleNode(reinterpret_cast<size_t>(unwindInfo), GTF_ICON_CONST_PTR);
    }
    else
    {
        unwindInfoNode = _compiler->gtNewIconNode(static_cast<int>(absoluteValue), TYP_I_IMPL);
    }
    GenTree* unwindInfoInit = _compiler->gtNewStoreLclFldNode(lclNum, TYP_I_IMPL, unwindInfoFieldOffset, unwindInfoNode);

    initRange.InsertAtEnd(unwindInfoNode);
    initRange.InsertAtEnd(unwindInfoInit);

    // Insert this into the current range (prolog) and let LSSA take care of the lowering.
    JITDUMP("Added precise virtual unwind frame initialization:\n");
    DISPRANGE(initRange);
    m_currentRange->InsertAtEnd(std::move(initRange));
}

bool Llvm::addVirtualUnwindFrameForExceptionHandling()
{
    static const unsigned UNWIND_INDEX_GROUP_NONE = -1;

    // Build the mapping of EH table indices to unwind indices.
    ArrayStack<unsigned>* indexMap = computeUnwindIndexMap();
    if (indexMap == nullptr)
    {
        // No catch handlers; no need for EH virtual unwinding.
        return false;
    }

    // Compute which blocks may throw and thus need an up-to-date unwind index.
    BitVecTraits blockTraits(_compiler->fgBBNumMax + 1, _compiler);
    BitVec blocksThatMayThrow = BitVecOps::MakeEmpty(&blockTraits);
    for (BasicBlock* block : _compiler->Blocks())
    {
        for (GenTree* node : LIR::AsRange(block))
        {
            if (mayPhysicallyThrow(node))
            {
                BitVecOps::AddElemD(&blockTraits, blocksThatMayThrow, block->bbNum);
                break;
            }
        }
    }

    class Inserter
    {
        struct IndexDef
        {
            BasicBlock* Block;
            unsigned Value;
        };

        struct UnwindIndexGroup
        {
            unsigned UnwindIndex;
        };

        Llvm* m_llvm;
        Compiler* m_compiler;
        ArrayStack<unsigned>* m_indexMap;
        BitVecTraits* m_blockTraits;
        BitVec m_blocksThatMayThrow;
        ArrayStack<UnwindIndexGroup> m_groups;
        ArrayStack<IndexDef> m_definedIndices;
        unsigned m_initialIndexValue = UNWIND_INDEX_NOT_IN_TRY;

    public:
        Inserter(Llvm* llvm, ArrayStack<unsigned>* indexMap, BitVecTraits* blockTraits, BitVec blocksThatMayThrow)
            : m_llvm(llvm)
            , m_compiler(llvm->_compiler)
            , m_indexMap(indexMap)
            , m_blockTraits(blockTraits)
            , m_blocksThatMayThrow(blocksThatMayThrow)
            , m_groups(m_compiler->getAllocator(CMK_Codegen))
            , m_definedIndices(m_compiler->getAllocator(CMK_Codegen))
        {
        }

        static bool IsCatchUnwindIndex(unsigned index)
        {
            return index >= UNWIND_INDEX_BASE;
        }

        bool BlockUsesUnwindIndex(BasicBlock* block)
        {
            // Exceptions thrown in filters do not unwind to their enclosing protected region and are
            // instead always caught by the dispatcher. Thus, filter blocks do not need the unwind index.
            return BitVecOps::IsMember(m_blockTraits, m_blocksThatMayThrow, block->bbNum) &&
                   !m_llvm->isBlockInFilter(block);
        }

        unsigned GetUnwindIndexForBlock(BasicBlock* block)
        {
            if (!BlockUsesUnwindIndex(block))
            {
                return UNWIND_INDEX_NONE;
            }
            if (!block->hasTryIndex())
            {
                return UNWIND_INDEX_NOT_IN_TRY;
            }

            // Assert that we will only see the most nested index for mutually protecting regions.
            unsigned ehIndex = block->getTryIndex();
            assert((ehIndex == 0) || !m_compiler->ehGetDsc(ehIndex)->ebdIsSameTry(m_compiler, ehIndex - 1));

            return m_indexMap->Bottom(ehIndex);
        }

        void DefineIndex(BasicBlock* block, unsigned indexValue)
        {
            JITDUMP("Setting unwind index in " FMT_BB " to %u", block->bbNum, indexValue);
            JITDUMPEXEC(PrintUnwindIndex(indexValue));
            JITDUMP("\n");

            // As a size optimization, the first block's index will be initialized by the init helper.
            if (block == m_compiler->fgFirstBB)
            {
                m_initialIndexValue = indexValue;
                return;
            }

            m_definedIndices.Push({block, indexValue});
        }

        bool SerializeResultsIntoIR()
        {
            bool allIndicesAreNotInTryCatch = !IsCatchUnwindIndex(m_initialIndexValue);
            if (allIndicesAreNotInTryCatch)
            {
                for (int i = 0; i < m_definedIndices.Height(); i++)
                {
                    if (IsCatchUnwindIndex(m_definedIndices.BottomRef(i).Value))
                    {
                        allIndicesAreNotInTryCatch = false;
                        break;
                    }
                }
            }

            // This can happen if we have try regions without any throws. The compiler is not great at removing them.
            if (allIndicesAreNotInTryCatch)
            {
                JITDUMP("All unwind indices were NOT_IN_TRY[_CATCH], skipping inserting the unwind frame\n");
                return false;
            }

            m_llvm->m_unwindIndexMap = m_indexMap;
            m_llvm->m_initialUnwindIndex = m_initialIndexValue;

            unsigned unwindFrameLclNum;
            unsigned unwindIndexFieldOffset;
            if (m_llvm->addTentativePreciseVirtualUnwindFrame())
            {
                unwindFrameLclNum = m_llvm->m_preciseVirtualUnwindFrameLclNum;
                unwindIndexFieldOffset = m_llvm->m_preciseVirtualUnwindFrameHasCallSite ? TARGET_POINTER_SIZE : 0;
            }
            else
            {
                noway_assert(m_llvm->m_virtualUnwindModel == CILVUM_Sparse);
                unwindFrameLclNum = m_compiler->lvaGrabTemp(false DEBUGARG("sparse virtual unwind frame"));
                unwindIndexFieldOffset = SPARSE_VIRTUAL_UNWIND_FRAME_UNWIND_INDEX_OFFSET;

                ClassLayout* unwindFrameLayout = m_compiler->typGetBlkLayout(SPARSE_VIRTUAL_UNWIND_FRAME_SIZE);
                m_compiler->lvaSetStruct(unwindFrameLclNum, unwindFrameLayout, /* unsafeValueClsCheck */ false);
                m_compiler->lvaSetVarAddrExposed(unwindFrameLclNum DEBUGARG(AddressExposedReason::ESCAPE_ADDRESS));
                m_compiler->lvaGetDesc(unwindFrameLclNum)->lvHasExplicitInit = true;

                ArrayStack<CORINFO_LLVM_EH_CLAUSE> clauses(m_compiler->getAllocator(CMK_Codegen));
                m_llvm->computeExceptionHandlingInfo(clauses);
                CORINFO_GENERIC_HANDLE ehInfoSymbol =
                    m_llvm->GetSparseVirtualUnwindInfo(&clauses.BottomRef(), clauses.Height());

                // For frames with an RPI transition, we will use RPI helpers that combine the transitions with unwind
                // frame linking.
                if (!m_compiler->opts.IsReversePInvoke())
                {
                    GenTree* ehInfoNode =
                        m_compiler->gtNewIconHandleNode(reinterpret_cast<size_t>(ehInfoSymbol), GTF_ICON_CONST_PTR);
                    GenTree* unwindFrameLclAddr = m_compiler->gtNewLclVarAddrNode(unwindFrameLclNum);
                    GenTreeIntCon* initialUnwindIndexNode = m_compiler->gtNewIconNode(m_initialIndexValue, TYP_I_IMPL);
                    GenTreeCall* initializeCall =
                        m_compiler->gtNewHelperCallNode(CORINFO_HELP_LLVM_EH_PUSH_VIRTUAL_UNWIND_FRAME, TYP_VOID,
                            unwindFrameLclAddr, ehInfoNode, initialUnwindIndexNode);

                    LIR::Range initRange;
                    initRange.InsertAtEnd(unwindFrameLclAddr);
                    initRange.InsertAtEnd(ehInfoNode);
                    initRange.InsertAtEnd(initialUnwindIndexNode);
                    initRange.InsertAtEnd(initializeCall);
                    m_llvm->lowerAndInsertIntoFirstBlock(std::move(initRange));
                }

                m_llvm->m_ehInfoSymbol = ehInfoSymbol;
                m_llvm->m_sparseVirtualUnwindFrameLclNum = unwindFrameLclNum;
            }

            for (int i = 0; i < m_definedIndices.Height(); i++)
            {
                const IndexDef& def = m_definedIndices.BottomRef(i);
                GenTree* indexValueNode = m_compiler->gtNewIconNode(def.Value);
                GenTree* indexValueStore = m_compiler->gtNewStoreLclFldNode(unwindFrameLclNum, TYP_INT,
                    unwindIndexFieldOffset, indexValueNode);

                // No need to lower these nodes at this point in time.
                LIR::Range& blockRange = LIR::AsRange(def.Block);
                GenTree* insertionPoint = FirstNonPhiOrCatchArgNode(blockRange);
                blockRange.InsertBefore(insertionPoint, indexValueNode);
                blockRange.InsertBefore(insertionPoint, indexValueStore);
            }

            // Explicit pops are only needed for explicitly linked (via TLS) sparse frames.
            if ((m_llvm->m_sparseVirtualUnwindFrameLclNum != BAD_VAR_NUM) && !m_compiler->opts.IsReversePInvoke())
            {
                for (BasicBlock* block : m_compiler->Blocks())
                {
                    // TODO-LLVM-EH: fold NOT_IN_TRY settings into pop calls when legal.
                    if (block->KindIs(BBJ_RETURN))
                    {
                        GenTree* lastNode = block->lastNode();
                        assert(lastNode->OperIs(GT_RETURN, GT_RETURN_SUSPEND));

                        GenTreeCall* popCall =
                            m_compiler->gtNewHelperCallNode(CORINFO_HELP_LLVM_EH_POP_VIRTUAL_UNWIND_FRAME, TYP_VOID);
                        LIR::Range popCallRange;
                        popCallRange.InsertAtBeginning(popCall);
                        m_llvm->lowerRange(block, popCallRange);
                        LIR::AsRange(block).InsertBefore(lastNode, std::move(popCallRange));
                    }
                }
            }

            return true;
        }

        void InsertDefinitionsBasedOnUnwindIndexGroups()
        {
            ArrayStack<BasicBlock*> blockList(m_compiler->getAllocator(CMK_Codegen), m_compiler->fgBBcount);
            BitVecTraits blockListTraits(m_compiler->fgBBNumMax + 1, m_compiler);
            BitVec blockListSet = BitVecOps::MakeEmpty(&blockListTraits);

            for (BasicBlock* block = m_compiler->fgLastBB; block != nullptr; block = block->Prev())
            {
                if (BlockUsesUnwindIndex(block))
                {
                    blockList.Push(block);
                    BitVecOps::AddElemD(&blockListTraits, blockListSet, block->bbNum);
                }

                SetGroup(block, UNWIND_INDEX_GROUP_NONE);
            }

            while (!blockList.Empty())
            {
                BasicBlock* block = blockList.Pop();
                unsigned blockUnwindIndex = GetUnwindIndexForBlock(block);
                unsigned blockUnwindIndexGroup = GetGroup(block);
                assert(BitVecOps::IsMember(&blockListTraits, blockListSet, block->bbNum));

                JITDUMP("At " FMT_BB, block->bbNum);
                JITDUMPEXEC(PrintUnwindIndex(blockUnwindIndex));
                JITDUMP(": ");
                JITDUMPEXEC(PrintUnwindIndexGroup(blockUnwindIndexGroup));

                if (blockUnwindIndex == UNWIND_INDEX_NONE)
                {
                    assert(blockUnwindIndexGroup != UNWIND_INDEX_GROUP_NONE);
                    blockUnwindIndex = GetGroupUnwindIndex(blockUnwindIndexGroup);
                }

                // Due to this dependency on "BlockPredsWithEH" we run after SSA, which computes and caches it.
                FlowEdge* allPredEdges = m_compiler->BlockPredsWithEH(block);

                bool allPredsUseTheSameUnwindIndex = true;
                unsigned selectedUnwindIndexGroup = blockUnwindIndexGroup;
                for (BasicBlock* predBlock : PredBlockList<false>(allPredEdges))
                {
                    unsigned predBlockUnwindIndex = GetUnwindIndexForBlock(predBlock);
                    unsigned predBlockUnwindIndexGroup = GetGroup(predBlock);
                    if (predBlockUnwindIndexGroup != UNWIND_INDEX_GROUP_NONE)
                    {
                        if (predBlockUnwindIndex == UNWIND_INDEX_NONE)
                        {
                            predBlockUnwindIndex = GetGroupUnwindIndex(predBlockUnwindIndexGroup);
                        }

                        assert(predBlockUnwindIndex == GetGroupUnwindIndex(predBlockUnwindIndexGroup));
                    }

                    if ((predBlockUnwindIndex != UNWIND_INDEX_NONE) && (predBlockUnwindIndex != blockUnwindIndex))
                    {
                        allPredsUseTheSameUnwindIndex = false;
                        break;
                    }

                    if (selectedUnwindIndexGroup == UNWIND_INDEX_GROUP_NONE)
                    {
                        selectedUnwindIndexGroup = predBlockUnwindIndexGroup;
                    }
                }

                const char* groupSelectionReason = nullptr;
                if (blockUnwindIndexGroup == UNWIND_INDEX_GROUP_NONE)
                {
                    if (!allPredsUseTheSameUnwindIndex || (selectedUnwindIndexGroup == UNWIND_INDEX_GROUP_NONE))
                    {
                        groupSelectionReason = "new";
                        blockUnwindIndexGroup = NewGroup(blockUnwindIndex);
                    }
                    else
                    {
                        groupSelectionReason = "selected";
                        blockUnwindIndexGroup = selectedUnwindIndexGroup;
                    }

                    SetGroup(block, blockUnwindIndexGroup);
                }

                JITDUMP(" -> ");
                JITDUMPEXEC(PrintUnwindIndexGroup(blockUnwindIndexGroup));
                JITDUMPEXEC(PrintUnwindIndex(blockUnwindIndex));
                if (groupSelectionReason != nullptr)
                {
                    JITDUMP(" - %s", groupSelectionReason);
                }
                assert(blockUnwindIndex == GetGroupUnwindIndex(blockUnwindIndexGroup));

                bool allPredsDefineTheSameUnwindIndex = allPredsUseTheSameUnwindIndex;
                if (allPredsUseTheSameUnwindIndex)
                {
                    for (BasicBlock* predBlock : PredBlockList<false>(allPredEdges))
                    {
                        unsigned predBlockUnwindIndexGroup = GetGroup(predBlock);
                        if (predBlockUnwindIndexGroup != UNWIND_INDEX_GROUP_NONE)
                        {
                            continue;
                        }

                        JITDUMP(", pred " FMT_BB " -> ", predBlock->bbNum);
                        INDEBUG(const char* reasonWhyNot);
                        if (!ExpandGroup(predBlock DEBUGARG(&reasonWhyNot)))
                        {
                            JITDUMP("GZ (%s)", reasonWhyNot);
                            allPredsDefineTheSameUnwindIndex = false;
                            continue;
                        }

                        if (!BitVecOps::IsMember(&blockListTraits, blockListSet, predBlock->bbNum))
                        {
                            BitVecOps::AddElemD(&blockListTraits, blockListSet, predBlock->bbNum);
                            blockList.Push(predBlock);
                        }

                        JITDUMPEXEC(PrintUnwindIndexGroup(blockUnwindIndexGroup));
                        SetGroup(predBlock, blockUnwindIndexGroup);
                    }
                }

                if (!allPredsDefineTheSameUnwindIndex || (allPredEdges == nullptr))
                {
                    // This will be an entry block to this unwind index group.
                    block->SetFlags(BBF_MARKED);
                }

                JITDUMP("\n");
            }

            JITDUMPEXEC(PrintUnwindIndexGroupsForBlocks());

            for (BasicBlock* block : m_compiler->Blocks())
            {
                if (block->HasFlag(BBF_MARKED))
                {
                    DefineIndex(block, GetGroupUnwindIndex(GetGroup(block)));
                    block->RemoveFlags(BBF_MARKED);
                }
            }
        }

    private:
        unsigned GetGroup(BasicBlock* block)
        {
            return static_cast<unsigned>(reinterpret_cast<size_t>(block->bbEmitCookie));
        }

        void SetGroup(BasicBlock* block, unsigned groupIndex)
        {
            block->bbEmitCookie = reinterpret_cast<void*>(static_cast<size_t>(groupIndex));
        }

        unsigned GetGroupUnwindIndex(unsigned groupIndex)
        {
            assert(groupIndex != UNWIND_INDEX_GROUP_NONE);
            return m_groups.BottomRef(groupIndex).UnwindIndex;
        }

        unsigned NewGroup(unsigned unwindIndex)
        {
            assert(unwindIndex != UNWIND_INDEX_NONE);
            unsigned groupIndex = m_groups.Height();
            m_groups.Push({unwindIndex});

            return groupIndex;
        }

        bool ExpandGroup(BasicBlock* predBlock DEBUGARG(const char** pReasonWhyNot))
        {
            // The compiler models exceptional flow such that the catch handler associated with a given
            // filter is "invoked" by it (the handler's entry is a normal successor of BBJ_EHFILTERRET).
            // This transition, while atomic in the flowgraph, is not so in execution because of the
            // dispatch code that runs before the handler is reached. This dispatch code relies on the
            // stack of virtual unwind frames remaining consistent. Letting filters alter the unwind
            // index would risk "freeing" this frame too early. Therefore, we must not place any filter
            // blocks in any group.
            if (m_llvm->isBlockInFilter(predBlock))
            {
                INDEBUG(*pReasonWhyNot = "in filter");
                return false;
            }

            // The compiler requires that blocks representing targets of finally returns remain empty.
            if (predBlock->isBBCallFinallyPairTail())
            {
                INDEBUG(*pReasonWhyNot = "finret target");
                return false;
            }

            // TODO-LLVM-CQ: design CQ-driven heuristics for group expansion.
            return true;
        }

#ifdef DEBUG
        void PrintUnwindIndex(unsigned index)
        {
            m_llvm->printUnwindIndex(m_indexMap, index);
        }

        void PrintUnwindIndexGroup(unsigned groupIndex)
        {
            if (groupIndex == UNWIND_INDEX_GROUP_NONE)
            {
                printf("GZ");
                return;
            }

            printf("G%u", groupIndex);
        }

        void PrintUnwindIndexGroupsForBlocks()
        {
            printf("Final unwind index groups:\n");
            for (BasicBlock* block : m_compiler->Blocks())
            {
                unsigned groupIndex = GetGroup(block);

                printf(FMT_BB " %s : ", block->bbNum, BlockUsesUnwindIndex(block) ? "(U)" : "   ");
                PrintUnwindIndexGroup(groupIndex);
                if (groupIndex != UNWIND_INDEX_GROUP_NONE)
                {
                    PrintUnwindIndex(GetGroupUnwindIndex(groupIndex));
                    if (block->HasFlag(BBF_MARKED))
                    {
                        printf(" ENTRY");
                    }
                }
                printf("\n");
            }
        }
#endif // DEBUG
    };

    Inserter inserter(this, indexMap, &blockTraits, blocksThatMayThrow);

    // We will use the more precise algorithm when optimizing.
    if (_compiler->m_domTree != nullptr)
    {
        inserter.InsertDefinitionsBasedOnUnwindIndexGroups();
    }
    else
    {
        for (BasicBlock* block : _compiler->Blocks())
        {
            unsigned index = inserter.GetUnwindIndexForBlock(block);
            if (index != UNWIND_INDEX_NONE)
            {
                inserter.DefineIndex(block, index);
            }
        }
    }

    return inserter.SerializeResultsIntoIR();
}

void Llvm::computeBlocksInFilters()
{
    unsigned bbNumMax = _compiler->fgBBNumMax;
    BitVecTraits bitVecTraits(_compiler->fgBBNumMax + 1, _compiler);
    
    for (EHblkDsc* ehDsc : EHClauses(_compiler))
    {
        if (ehDsc->HasFilter())
        {
            for (BasicBlock* block : _compiler->Blocks(ehDsc->ebdFilter, ehDsc->BBFilterLast()))
            {
                if (m_blocksInFilters == BitVecOps::UninitVal())
                {
                    m_blocksInFilters = BitVecOps::MakeEmpty(&bitVecTraits);
                }

                BitVecOps::AddElemD(&bitVecTraits, m_blocksInFilters, block->bbNum);
            }
        }
    }
}

ArrayStack<unsigned>* Llvm::computeUnwindIndexMap()
{
    unsigned lastUnwindIndex = UNWIND_INDEX_BASE;
    CompAllocator alloc = _compiler->getAllocator(CMK_Codegen);
    ArrayStack<unsigned>* indexMap = new (alloc) ArrayStack<unsigned>(alloc, _compiler->compHndBBtabCount);
    for (EHblkDsc* ehDsc : EHClauses(_compiler))
    {
        if (ehDsc->HasCatchHandler())
        {
            indexMap->Push(lastUnwindIndex++);
        }
        else
        {
            // Assume for a start that this fault will not use the unwind index.
            indexMap->Push(UNWIND_INDEX_NOT_IN_TRY);
        }
    }

    if (lastUnwindIndex == UNWIND_INDEX_BASE)
    {
        return nullptr;
    }

    // Now revisit our assumption about faults with this inner-to-outer loop.
    for (unsigned ehIndex = 0; ehIndex < _compiler->compHndBBtabCount; ehIndex++)
    {
        EHblkDsc* ehDsc = _compiler->ehGetDsc(ehIndex);
        if ((indexMap->Bottom(ehIndex) != UNWIND_INDEX_NOT_IN_TRY) &&
            (ehDsc->ebdEnclosingHndIndex != EHblkDsc::NO_ENCLOSING_INDEX) &&
            (indexMap->Bottom(ehDsc->ebdEnclosingHndIndex) == UNWIND_INDEX_NOT_IN_TRY))
        {
            // The enclosing fault may use the unwind index. Make sure not to pop the frame too early.
            indexMap->BottomRef(ehDsc->ebdEnclosingHndIndex) = UNWIND_INDEX_NOT_IN_TRY_CATCH;
        }
    }

    // Now assign indices to potentially nested regions protected by fault/finally handlers.
    for (unsigned ehIndex = _compiler->compHndBBtabCount - 1; ehIndex != -1; ehIndex--)
    {
        EHblkDsc* ehDsc = _compiler->ehGetDsc(ehIndex);
        if (ehDsc->HasCatchHandler())
        {
            continue;
        }

        // Since we're iterating outer-to-inner, all enclosing unwind indices are already correct.
        if (ehDsc->ebdEnclosingTryIndex != EHblkDsc::NO_ENCLOSING_INDEX)
        {
            unsigned enclosingUnwindIndex = indexMap->Bottom(ehDsc->ebdEnclosingTryIndex);
            if (enclosingUnwindIndex != UNWIND_INDEX_NOT_IN_TRY)
            {
                indexMap->BottomRef(ehIndex) = enclosingUnwindIndex;
            }
        }
    }

#ifdef DEBUG
    if (_compiler->verbose)
    {
        printf("Unwind index map:\n");
        for (unsigned ehIndex = 0; ehIndex < _compiler->compHndBBtabCount; ehIndex++)
        {
            printf("EH#%u:", ehIndex);
            printUnwindIndex(indexMap, indexMap->Bottom(ehIndex));
            printf("\n");
        }
    }
#endif // DEBUG

    return indexMap;
}

void Llvm::computeExceptionHandlingInfo(ArrayStack<CORINFO_LLVM_EH_CLAUSE>& clauses)
{
    JITDUMP("\nGenerating the unwind table:\n")
    for (unsigned ehIndex = 0; ehIndex < _compiler->compHndBBtabCount; ehIndex++)
    {
        EHblkDsc* ehDsc = _compiler->ehGetDsc(ehIndex);
        if (ehDsc->HasCatchHandler())
        {
            CORINFO_LLVM_EH_CLAUSE clause{};
            if (ehDsc->HasFilter())
            {
                clause.Flags = CORINFO_EH_CLAUSE_FILTER;
                clause.FilterIndex = ehIndex;
            }
            else
            {
                clause.Flags = CORINFO_EH_CLAUSE_NONE;
                clause.ClauseTypeToken = ehDsc->ebdTyp;
            }

            if (ehDsc->ebdEnclosingTryIndex != EHblkDsc::NO_ENCLOSING_INDEX)
            {
                clause.EnclosingIndex = m_unwindIndexMap->Bottom(ehDsc->ebdEnclosingTryIndex);
            }
            else
            {
                clause.EnclosingIndex = UNWIND_INDEX_NOT_IN_TRY;
            }

            unsigned unwindIndex = m_unwindIndexMap->Bottom(ehIndex);
            JITDUMP("EH#%u: T%u, ", unwindIndex, ehIndex);
            if (clause.EnclosingIndex != UNWIND_INDEX_NOT_IN_TRY)
            {
                JITDUMP("enclosed by EH#%i ", clause.EnclosingIndex);
            }
            else
            {
                JITDUMP("top-level ");
            }
            if ((clause.Flags & CORINFO_EH_CLAUSE_FILTER) != 0)
            {
                JITDUMP("(filter: '%s')\n", GetMangledFilterFuncletName(clause.FilterIndex));
            }
            else
            {
                JITDUMP("(class: 0x%04X)\n", clause.ClauseTypeToken);
            }

            assert((unwindIndex - UNWIND_INDEX_BASE) == static_cast<unsigned>(clauses.Height()));
            clauses.Push(clause);
        }
    }

    assert(clauses.Height() > 0);
}

//------------------------------------------------------------------------
// mayPhysicallyThrow: Can this node throw?
//
// Certain nodes, such as allocator helpers, are marked no-throw in the Jit
// model, but we must still generate code that allows for the catching of
// exceptions they may produce.
//
// Arguments:
//    node - The node in question
//
// Return Value:
//    Whether "node" may physically throw.
//
bool Llvm::mayPhysicallyThrow(GenTree* node)
{
    if (node->IsCall())
    {
        if (node->IsHelperCall())
        {
            return helperCallMayPhysicallyThrow(node->AsCall()->GetHelperNum());
        }

        // We do not support exceptions propagating through native<->managed boundaries. The exception is the throwing
        // of EntryPointNotFoundException for calls to imports the host does not provide.
        if (node->AsCall()->IsUnmanaged())
        {
            return m_hostImportCalls.Lookup(node);
        }
    }

    // Codegen checks the alignment of an atomic access it cannot prove aligned, and throws
    // "DataMisalignedException" from the check (see "emitAtomicForAddress").
    if (node->OperIs(GT_XADD, GT_XORR, GT_XAND, GT_XCHG, GT_CMPXCHG) && !atomicsAcceptMisalignedAddresses() &&
        !isAddressAligned(node->AsIndir()->Addr(), genTypeSize(node)))
    {
        return true;
    }

    if (node->OperIs(GT_LCLHEAP))
    {
        // This is supposed to throw SO, but we don't implement that currently.
        // TODO-LLVM: come up with a way to do so...?
        return false;
    }

    return node->OperMayThrow(_compiler);
}

//------------------------------------------------------------------------
// mayVirtuallyUnwind: Can this node virtually unwind?
//
// Nodes may virtually unwind by throwing an exception or collecting
// the stack trace.
//
// Arguments:
//    node - The node in question
//
// Return Value:
//    Whether "node" may cause virtual unwinding (through this method).
//
bool Llvm::mayVirtuallyUnwind(GenTree* node)
{
    // Calls may virtually unwind, even if they never throw.
    if (node->OperRequiresCallFlag(_compiler))
    {
        if (node->OperIs(GT_KEEPALIVE))
        {
            // Not an actual call.
            return false;
        }

        if (node->IsHelperCall())
        {
            // A handful of helpers we know will never unwind.
            return helperCallMayVirtuallyUnwind(node->AsCall()->GetHelperNum());
        }

        return true;
    }

    // Nodes that may throw may virtually unwind.
    if (mayPhysicallyThrow(node))
    {
        return true;
    }

    return false;
}

//------------------------------------------------------------------------
// isBlockInFilter: Is this block part of a filter funclet?
//
// Only valid to call after "computeBlocksInFilters" has run.
//
// Arguments:
//    block - The block in question
//
// Return Value:
//    Whether "block" is part of a filter funclet.
//
bool Llvm::isBlockInFilter(BasicBlock* block) const
{
    if (m_blocksInFilters == BitVecOps::UninitVal())
    {
        assert(!block->hasHndIndex() || !_compiler->ehGetBlockHndDsc(block)->InFilterRegionBBRange(block));
        return false;
    }

    // Ideally, this would be a flag (BBF_*), but we make do with a bitset for now to avoid modifying the frontend.
    BitVecTraits bitVecTraits(_compiler->fgBBNumMax + 1, _compiler);
    return BitVecOps::IsMember(&bitVecTraits, m_blocksInFilters, block->bbNum);
}

#ifdef DEBUG
void Llvm::printUnwindIndex(ArrayStack<unsigned>* indexMap, unsigned index)
{
    printf(" (");
    switch (index)
    {
        case UNWIND_INDEX_NONE:
            printf("NO");
            break;
        case UNWIND_INDEX_NOT_IN_TRY:
            printf("ZR");
            break;
        case UNWIND_INDEX_NOT_IN_TRY_CATCH:
            printf("ZF");
            break;
        default:
            for (unsigned ehIndex = 0; ehIndex < _compiler->compHndBBtabCount; ehIndex++)
            {
                EHblkDsc* ehDsc = _compiler->ehGetDsc(ehIndex);
                if (ehDsc->HasCatchHandler() && (indexMap->Bottom(ehIndex) == index))
                {
                    printf("T%u", ehIndex);
                    break;
                }
            }
            break;
    }
    printf(")");
}
#endif // DEBUG
