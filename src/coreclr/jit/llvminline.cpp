// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "llvm.h"
#include "llvmconsole.h"

// TODO-LLVM-Upstream: figure out how to fix these warnings in LLVM headers.
#pragma warning(push)
#pragma warning(disable : 4242)
#pragma warning(disable : 4244)
#pragma warning(disable : 4267)
// PAL annotations collide with identifiers in the standard library.
#pragma push_macro("__valid")
#undef __valid
#include "llvm/ADT/MapVector.h"
#include "llvm/ADT/SetVector.h"
#include "llvm/Analysis/BlockFrequencyInfo.h"
#include "llvm/Analysis/BranchProbabilityInfo.h"
#include "llvm/Analysis/LoopInfo.h"
#include "llvm/IR/Dominators.h"
#pragma pop_macro("__valid")
#include "llvm/IR/IntrinsicInst.h"
#include "llvm/IR/MDBuilder.h"
#include "llvm/Transforms/Utils/BasicBlockUtils.h"
#pragma warning(pop)
#include "llvmjitassert.h"
#include "../nativeaot/Runtime/Llvm/ShadowStackHeader.h"

// Use the offsets checked by the target runtime's AsmOffsetsVerify.cpp. The compiler
// process and the target may have different pointer widths.
namespace
{
#pragma push_macro("HOST_64BIT")
#undef HOST_64BIT
#ifdef TARGET_64BIT
#define HOST_64BIT 1
#endif
#define PLAT_ASM_OFFSET(value, cls, member) constexpr unsigned cls##_##member = 0x##value;
#define PLAT_ASM_SIZEOF(value, cls)
#define PLAT_ASM_CONST(value, name) constexpr unsigned Offset_##name = 0x##value;
#include "../nativeaot/Runtime/AsmOffsets.h"
#undef PLAT_ASM_CONST
#undef PLAT_ASM_SIZEOF
#undef PLAT_ASM_OFFSET
#pragma pop_macro("HOST_64BIT")

// Emit each fast path once per module. Clang inlines it at the original call or invoke,
// preserving the caller's unwind destination and keeping the uncommon path out of line.
class RuntimeHelpers
{
    Module& module;
    const llvm::DenseMap<Value*, unsigned>& compactSizes;
    llvm::IRBuilder<> ir;
    Type* ptr;
    llvm::IntegerType* sizeType;
    llvm::SmallVector<std::pair<llvm::CallBase*, Function*>, 0> threadCalls;
    llvm::DenseMap<Function*, llvm::CallInst*> reversePInvokes;

    llvm::BasicBlock* block(Function* fn, const char* name)
    {
        return llvm::BasicBlock::Create(module.getContext(), name, fn);
    }

    Value* offset(Value* base, unsigned bytes)
    {
        return ir.CreateConstGEP1_64(ir.getInt8Ty(), base, bytes);
    }

    Value* threadStorage()
    {
        auto* storage = llvm::cast<llvm::GlobalVariable>(
            module.getOrInsertGlobal("tls_CurrentThread", llvm::ArrayType::get(ir.getInt8Ty(), 0)));
        storage->setThreadLocal(true);
        return storage;
    }

    // The current thread, passed by "passThread" as the last argument of the helper being emitted.
    Value* thread()
    {
        Function* fn = ir.GetInsertBlock()->getParent();
        return fn->getArg(static_cast<unsigned>(fn->arg_size() - 1));
    }

    // Whether generated code finds the data of the current thread through the shadow stack, see ShadowStackHeader.h.
    bool hasShadowStackHeader()
    {
        return module.getTargetTriple().isMacOSX();
    }

    // Find the calls that return the shadow stack pointer to the methods that native code calls. They are in the entry
    // block, before anything that uses the pointer. All other functions get it as their first parameter.
    void findReversePInvokes()
    {
        for (const char* name : {"RhpReversePInvoke", "RhpReversePInvokeAndPushSparseVirtualUnwindFrame"})
        {
            Function* helper = module.getFunction(name);
            if (helper == nullptr)
            {
                continue;
            }
            for (auto* user : helper->users())
            {
                auto* call = llvm::dyn_cast<llvm::CallInst>(user);
                if ((call != nullptr) && (call->getCalledFunction() == helper))
                {
                    assert(call->getParent()->isEntryBlock());
                    reversePInvokes[call->getFunction()] = call;
                }
            }
        }
    }

    // The address of a field in the header of the shadow stack that "fn" runs on. The pointer is masked as an integer
    // and not with "llvm.ptrmask": LLVM's alias analysis takes the result of that intrinsic for the unmasked pointer,
    // so it would mistake the field for the slot of the frame that has the same offset.
    Value* headerField(Function* fn, unsigned fieldOffset)
    {
        Value* shadowStack = reversePInvokes.lookup(fn);
        if (shadowStack == nullptr)
        {
            shadowStack = fn->getArg(0);
        }
        Value* start = ir.CreateAnd(ir.CreatePtrToInt(shadowStack, sizeType), ~(SHADOW_STACK_MAPPING_ALIGNMENT - 1));
        return offset(ir.CreateIntToPtr(start, ptr), fieldOffset);
    }

    // Replace the thread-local variables that have a field in the header of the shadow stack. This is left to the end
    // of the module because the passes that move the initialization of the shadow frame and the check of the limit to
    // the paths that need them take every use of the shadow stack pointer for a use of the frame.
    void useShadowStackHeader()
    {
        const std::pair<const char*, unsigned> fields[] = {
            {"tls_InlinedThreadStatics", OFFSETOF__ShadowStackHeader__m_threadStaticRoot},
            {"RhpShadowStackLimit", OFFSETOF__ShadowStackHeader__m_pShadowStackLimit},
            {"RhpNativeStackLimit", OFFSETOF__ShadowStackHeader__m_pNativeStackLimit},
        };
        for (auto& [name, fieldOffset] : fields)
        {
            llvm::GlobalVariable* variable = module.getGlobalVariable(name);
            if (variable == nullptr)
            {
                continue;
            }
            for (llvm::Use& use : llvm::make_early_inc_range(variable->uses()))
            {
                auto* user = llvm::cast<Instruction>(use.getUser());
                ir.SetInsertPoint(user);
                Value* address = headerField(user->getFunction(), fieldOffset);
                if (llvm::isa<llvm::LoadInst>(user))
                {
                    use.set(address);
                }
                else
                {
                    assert(llvm::cast<llvm::IntrinsicInst>(user)->getIntrinsicID() ==
                           llvm::Intrinsic::threadlocal_address);
                    user->replaceAllUsesWith(address);
                    user->eraseFromParent();
                }
            }
        }
    }

    // The current thread, for the calls that "home" dominates. It is a thread-local variable, and the header of the
    // shadow stack, where there is one, has its address.
    Value* lookUpThread(llvm::BasicBlock* home)
    {
        ir.SetInsertPoint(home, home->getFirstInsertionPt());
        if (!hasShadowStackHeader())
        {
            return ir.CreateThreadLocalAddress(threadStorage());
        }

        Function* fn = home->getParent();
        llvm::CallInst* reversePInvoke = reversePInvokes.lookup(fn);
        if ((reversePInvoke != nullptr) && (reversePInvoke->getParent() == home))
        {
            ir.SetInsertPoint(reversePInvoke->getNextNode());
        }

        // The runtime writes the field before managed code runs on the thread, and never changes it.
        auto* current = ir.CreateLoad(ptr, headerField(fn, OFFSETOF__ShadowStackHeader__m_pThread));
        llvm::MDBuilder builder(module.getContext());
        llvm::MDNode* empty = llvm::MDNode::get(module.getContext(), {});
        auto number = [&](uint64_t value) {
            return llvm::MDNode::get(module.getContext(), builder.createConstant(ir.getInt64(value)));
        };
        current->setMetadata(llvm::LLVMContext::MD_invariant_load, empty);
        current->setMetadata(llvm::LLVMContext::MD_nonnull, empty);
        current->setMetadata(llvm::LLVMContext::MD_noundef, empty);
        current->setMetadata(llvm::LLVMContext::MD_align, number(TARGET_POINTER_SIZE));
        current->setMetadata(llvm::LLVMContext::MD_dereferenceable,
                             number(Thread_m_pTransitionFrame + TARGET_POINTER_SIZE));
        return inRegion(current, LlvmMemoryRegion::RuntimeData);
    }

    Function* redirect(Function* helper, bool takesThread = false, bool redirectAll = true, bool shareAllocations = false)
    {
        FunctionType* type = helper->getFunctionType();
        if (takesThread)
        {
            llvm::SmallVector<Type*, 4> params(type->params());
            params.push_back(ptr);
            type = FunctionType::get(type->getReturnType(), params, false);
        }
        Function* fn = Function::Create(type, Function::InternalLinkage, helper->getName() + ".inline", &module);
        fn->addFnAttr(llvm::Attribute::AlwaysInline);
        auto isCall = [helper](llvm::Use& use) {
            auto* call = llvm::dyn_cast<llvm::CallBase>(use.getUser());
            return (call != nullptr) && call->isCallee(&use) && (call->getCalledFunction() == helper);
        };
        if (redirectAll && takesThread)
        {
            llvm::DenseMap<Function*, unsigned> sites;
            if (shareAllocations)
            {
                for (llvm::Use& use : helper->uses())
                {
                    if (isCall(use))
                        sites[llvm::cast<llvm::CallBase>(use.getUser())->getFunction()]++;
                }
            }
            for (llvm::Use& use : helper->uses())
            {
                if (isCall(use))
                {
                    auto* call = llvm::cast<llvm::CallBase>(use.getUser());
                    Function* caller = call->getFunction();
                    // Share repeated expansions in size builds. Keep the inline
                    // fast path for isolated allocations and hot callers.
                    if (shareAllocations && caller->hasOptSize() && !caller->hasFnAttribute(llvm::Attribute::Hot) &&
                        sites.lookup(caller) >= 2)
                        continue;
                    threadCalls.push_back({call, fn});
                }
            }
        }
        else if (redirectAll)
        {
            helper->replaceUsesWithIf(fn, isCall);
        }
        ir.SetInsertPoint(block(fn, "entry"));
        return fn;
    }

    // Code optimized for size keeps its calls of the helper, which starts with the same fast path: inline, that path
    // takes several times the size of the call.
    Function* redirectUnlessOptSize(Function* helper)
    {
        Function* fn = redirect(helper);
        fn->replaceUsesWithIf(helper, [](llvm::Use& use) {
            return llvm::cast<llvm::CallBase>(use.getUser())->getFunction()->hasOptSize();
        });
        return fn;
    }

    // Choose the blocks of "caller" which look up the current thread for "calls", such that every reachable call is
    // dominated by exactly one of them and the summed execution frequency of the blocks is minimal, as LLVM's
    // ConstantHoisting places constants. Ties go to the dominator. Size builds use one block, the nearest one that
    // dominates all of the calls. An EH pad has to stay first in its block and a catchswitch block takes no other
    // instruction, so pads are never chosen. The result is empty if no call is reachable.
    static llvm::SmallVector<llvm::BasicBlock*, 4> threadLookupBlocks(
        Function& caller, llvm::DominatorTree& dominators, llvm::ArrayRef<std::pair<llvm::CallBase*, Function*>> calls)
    {
        llvm::SmallVector<llvm::BasicBlock*, 4> sites;
        llvm::BasicBlock* home = nullptr;
        for (auto& [call, fn] : calls)
        {
            llvm::BasicBlock* site = call->getParent();
            if (dominators.isReachableFromEntry(site))
            {
                sites.push_back(site);
                home = (home == nullptr) ? site : dominators.findNearestCommonDominator(home, site);
            }
        }
        if (home == nullptr)
        {
            return {};
        }
        if (caller.hasOptSize())
        {
            // This leaves only the pad's block, not its funclet.
            while (home->isEHPad())
            {
                home = dominators.getNode(home)->getIDom()->getBlock();
            }
            return {home};
        }

        // A call in the common dominator forces the lookup to be there or higher up. Outside of loops, a block runs
        // no more often than the blocks that dominate it, so block frequencies cannot give a better place.
        llvm::LoopInfo loops(dominators);
        if (!home->isEHPad() && llvm::is_contained(sites, home) && (loops.getLoopFor(home) == nullptr))
        {
            return {home};
        }

        struct Subtree
        {
            llvm::SmallVector<llvm::BasicBlock*, 4> blocks;
            llvm::BlockFrequency frequency;
            bool uncovered = false; // Has a call that only a block higher up can cover.
        };
        llvm::DenseMap<llvm::BasicBlock*, Subtree> subtrees;
        llvm::SetVector<llvm::DomTreeNode*> nodes;
        for (llvm::BasicBlock* site : sites)
        {
            subtrees[site].uncovered = true;
            for (llvm::DomTreeNode* node = dominators.getNode(site); (node != nullptr) && nodes.insert(node);
                 node = node->getIDom())
            {
            }
        }

        llvm::SmallVector<llvm::DomTreeNode*, 16> bottomUp(nodes.begin(), nodes.end());
        llvm::stable_sort(bottomUp, [](llvm::DomTreeNode* left, llvm::DomTreeNode* right) {
            return left->getLevel() > right->getLevel();
        });

        llvm::BranchProbabilityInfo probabilities(caller, loops, nullptr, &dominators);
        llvm::BlockFrequencyInfo frequencies(caller, probabilities, loops);
        for (llvm::DomTreeNode* node : bottomUp)
        {
            llvm::BasicBlock* current = node->getBlock();
            Subtree subtree = std::move(subtrees[current]);
            llvm::BlockFrequency frequency = frequencies.getBlockFreq(current);
            if (!current->isEHPad() && (subtree.uncovered || (frequency <= subtree.frequency)))
            {
                subtree.blocks.assign(1, current);
                subtree.frequency = frequency;
                subtree.uncovered = false;
            }
            if (node->getIDom() == nullptr)
            {
                return subtree.blocks;
            }

            Subtree& parent = subtrees[node->getIDom()->getBlock()];
            parent.blocks.append(subtree.blocks.begin(), subtree.blocks.end());
            parent.frequency += subtree.frequency;
            parent.uncovered |= subtree.uncovered;
        }
        llvm_unreachable("The entry block is the root of every dominator tree path");
    }

    // A backend materializes a thread-local address in every block that names the variable, which costs a call on
    // some targets, such as __aeabi_read_tp with "-mtp=soft". Compute it explicitly instead, in the blocks chosen by
    // "threadLookupBlocks": a method that allocates only on rare paths does not pay on its common one, and one that
    // allocates in a loop can look the thread up outside of it.
    void passThread()
    {
        if (threadCalls.empty())
        {
            return;
        }

        llvm::MapVector<Function*, llvm::SmallVector<std::pair<llvm::CallBase*, Function*>, 4>> callers;
        for (auto& threadCall : threadCalls)
        {
            callers[threadCall.first->getFunction()].push_back(threadCall);
        }
        for (auto& [caller, calls] : callers)
        {
            llvm::DominatorTree dominators(*caller);
            llvm::SmallVector<llvm::BasicBlock*, 4> blocks = threadLookupBlocks(*caller, dominators, calls);
            if (blocks.empty())
            {
                blocks.push_back(&caller->getEntryBlock());
            }
            llvm::DenseMap<llvm::BasicBlock*, Value*> lookups;
            for (llvm::BasicBlock* home : blocks)
            {
                lookups[home] = lookUpThread(home);
            }

            for (auto& [call, fn] : calls)
            {
                // Any lookup is valid for an unreachable call.
                Value* currentThread = lookups.lookup(blocks.front());
                for (llvm::DomTreeNode* node = dominators.getNode(call->getParent()); node != nullptr;
                     node = node->getIDom())
                {
                    if (Value* lookup = lookups.lookup(node->getBlock()))
                    {
                        currentThread = lookup;
                        break;
                    }
                }
                llvm::SmallVector<Value*, 4> args(call->args());
                args.push_back(currentThread);
                llvm::SmallVector<llvm::OperandBundleDef, 1> bundles;
                call->getOperandBundlesAsDefs(bundles);
                llvm::CallBase* replacement;
                if (auto* invoke = llvm::dyn_cast<llvm::InvokeInst>(call))
                {
                    replacement = llvm::InvokeInst::Create(fn, invoke->getNormalDest(), invoke->getUnwindDest(), args,
                                                           bundles, "", call->getIterator());
                }
                else
                {
                    auto* plainCall = llvm::CallInst::Create(fn, args, bundles, "", call->getIterator());
                    plainCall->setTailCallKind(llvm::cast<llvm::CallInst>(call)->getTailCallKind());
                    replacement = plainCall;
                }
                replacement->setCallingConv(call->getCallingConv());
                replacement->setAttributes(call->getAttributes());
                replacement->copyMetadata(*call);
                replacement->takeName(call);
                call->replaceAllUsesWith(replacement);
                call->eraseFromParent();
            }
        }
    }

    // Fuse resolution and the following indirect call only when the two calls
    // share a shadow frame. This keeps the caller's live roots available during
    // a cache miss. An intervening exception check or a reload must stay put.
    void dispatch()
    {
        Function* resolver = module.getFunction("RhpResolveInterfaceDispatch");
        const auto& triple = module.getTargetTriple();
        if ((resolver == nullptr) || !(triple.isX86_64() || triple.isAArch64()))
        {
            return;
        }

        llvm::SmallVector<llvm::CallInst*, 16> sites;
        for (auto* user : resolver->users())
        {
            auto* site = llvm::dyn_cast<llvm::CallInst>(user);
            if ((site != nullptr) && (site->getCalledFunction() == resolver) && site->hasOneUse() && (site->arg_size() == 3) &&
                llvm::isa<llvm::GlobalVariable>(site->getArgOperand(2)))
            {
                sites.push_back(site);
            }
        }

        for (auto* site : sites)
        {
            auto* call = llvm::dyn_cast<llvm::CallInst>(*site->user_begin());
            if ((call == nullptr) || (call->getCalledOperand() != site) || (call->getParent() != site->getParent()) ||
                (call->arg_size() < 2) || (call->getArgOperand(1) != site->getArgOperand(1)) ||
                (call->getCallingConv() != llvm::CallingConv::C) || call->getFunctionType()->isVarArg() ||
                call->hasOperandBundles() || site->hasOperandBundles())
            {
                continue;
            }

            Value* frame = site->getArgOperand(0);
            Value* nextFrame = call->getArgOperand(0);
            if (frame != nextFrame)
            {
                auto* gep = llvm::dyn_cast<llvm::GetElementPtrInst>(frame);
                auto* next = llvm::dyn_cast<llvm::GetElementPtrInst>(nextFrame);
                if ((gep == nullptr) || (next == nullptr) || !gep->isIdenticalTo(next))
                {
                    continue;
                }
            }
            auto* following = site->getNextNode();
            if ((following != call) && ((following != nextFrame) || (following->getNextNode() != call)))
            {
                continue;
            }

            Value* cell = site->getArgOperand(2);
            FunctionType* type = call->getFunctionType();
            auto* stub = Function::Create(type, Function::InternalLinkage, cell->getName() + ".dispatch", &module);
            stub->setAttributes(call->getAttributes());
            stub->addFnAttr(llvm::Attribute::NoInline);
            stub->setUWTableKind(llvm::UWTableKind::Sync);
            auto* hit = block(stub, "hit");
            auto* cached = block(stub, "cached");
            auto* miss = block(stub, "miss");
            auto* tail = block(stub, "tail");
            ir.SetInsertPoint(hit);
            // DispatchCell publishes its code pointer before the matching type.
            auto* mt = ir.CreateLoad(ptr, cell);
            mt->setAtomic(llvm::AtomicOrdering::Acquire);
            auto* obj = stub->getArg(1);
            ir.CreateCondBr(ir.CreateICmpEQ(mt, ir.CreateLoad(ptr, obj)), cached, miss);
            ir.SetInsertPoint(cached);
            Value* code = ir.CreateLoad(ptr, offset(cell, TARGET_POINTER_SIZE));
            ir.CreateBr(tail);
            ir.SetInsertPoint(miss);
            Value* resolved = ir.CreateCall(resolver, {stub->getArg(0), obj, cell});
            ir.CreateBr(tail);
            ir.SetInsertPoint(tail);
            auto* target = ir.CreatePHI(ptr, 2);
            target->addIncoming(code, cached);
            target->addIncoming(resolved, miss);
            llvm::SmallVector<Value*, 8> args;
            for (auto& arg : stub->args())
            {
                args.push_back(&arg);
            }
            auto* transfer = ir.CreateCall(type, target, args);
            transfer->setAttributes(call->getAttributes());
            transfer->setTailCallKind(llvm::CallInst::TCK_MustTail);
            if (type->getReturnType()->isVoidTy())
            {
                ir.CreateRetVoid();
            }
            else
            {
                ir.CreateRet(transfer);
            }
            call->setCalledFunction(stub);
            site->eraseFromParent();
        }
    }

#ifdef TARGET_64BIT
    // See Runtime/Llvm/PInvoke.cpp. Keep attachment, unusual alignments and
    // suspension in the runtime. Windows orders publication of cooperative
    // mode against the trap check with the suspender's process-wide barrier.
    void reverseTransition()
    {
        Function* helper = module.getFunction("RhpReversePInvoke");
        if (!helper || !helper->isDeclaration() ||
            helper->getFunctionType() != FunctionType::get(ptr, {sizeType}, false))
            return;

        Function* fn = redirect(helper);
        auto* enter = block(fn, "enter");
        auto* restore = block(fn, "restore");
        auto* slow = block(fn, "slow");
        auto* done = block(fn, "done");
        auto* likely = llvm::MDBuilder(module.getContext()).createBranchWeights(1024, 1);
        Value* current = ir.CreateThreadLocalAddress(threadStorage());
        Value* slot = offset(current, Thread_m_pTransitionFrame);
        Value* previous = ir.CreateLoad(ptr, slot, true);
        Value* noAlignment = ir.CreateIsNull(fn->getArg(0));
        ir.CreateCondBr(ir.CreateAnd(noAlignment, ir.CreateIsNotNull(previous)), enter, slow, likely);

        ir.SetInsertPoint(enter);
        // TOP_OF_STACK_MARKER denotes a thread with no managed caller.
        auto* marker = llvm::ConstantExpr::getIntToPtr(llvm::ConstantInt::getAllOnesValue(sizeType), ptr);
        Value* bottom = ir.CreateLoad(ptr, offset(current, Thread_m_pShadowStackBottom));
        Value* frame = ir.CreateSelect(ir.CreateICmpEQ(previous, marker), bottom, previous);
        ir.CreateStore(previous, offset(frame, ReversePInvokeFrame_m_savedPInvokeTransitionFrame));
        ir.CreateStore(llvm::Constant::getNullValue(ptr), slot, true)->setAtomic(llvm::AtomicOrdering::Release);
        auto* trap = module.getOrInsertGlobal("RhpTrapThreads", ir.getInt32Ty());
        // Keep managed accesses between the trap check and the switch
        // back to preemptive mode even after inlining and scheduling.
        auto* flags = ir.CreateLoad(ir.getInt32Ty(), trap, true);
        flags->setAtomic(llvm::AtomicOrdering::Acquire);
        ir.CreateCondBr(ir.CreateIsNull(ir.CreateAnd(flags, 1)), done, restore, likely);

        ir.SetInsertPoint(restore);
        ir.CreateStore(previous, slot, true);
        ir.CreateBr(slow);
        ir.SetInsertPoint(slow);
        ir.CreateRet(ir.CreateCall(helper, {fn->getArg(0)}));
        ir.SetInsertPoint(done);
        ir.CreateRet(frame);
    }

    void reverseTransitionReturn()
    {
        Function* helper = module.getFunction("RhpReversePInvokeReturn");
        if (!helper || !helper->isDeclaration() ||
            helper->getFunctionType() != FunctionType::get(ir.getVoidTy(), {ptr}, false))
            return;

        Function* fn = redirect(helper);
        Value* saved = offset(fn->getArg(0), ReversePInvokeFrame_m_savedPInvokeTransitionFrame);
        Value* current = ir.CreateThreadLocalAddress(threadStorage());
        auto* leave = ir.CreateStore(ir.CreateLoad(ptr, saved), offset(current, Thread_m_pTransitionFrame), true);
        leave->setAtomic(llvm::AtomicOrdering::Release);
        ir.CreateRetVoid();
    }
#endif

    // See Thread::InlinePInvoke and InlinePInvokeReturn. The suspender issues the
    // process-wide barrier. Publish cooperative mode before reading the trap flag.
    void transition(StringRef name, bool returning)
    {
        Function* helper = module.getFunction(name);
        if ((helper == nullptr) || !helper->isDeclaration() ||
            (helper->getFunctionType() != FunctionType::get(ir.getVoidTy(), {ptr}, false)))
        {
            return;
        }
        Function* fn = redirect(helper, /* takesThread */ true);
        Value* frame = fn->getArg(0);
        Value* value = returning ? llvm::Constant::getNullValue(ptr) : frame;
        ir.CreateStore(value, offset(thread(), Thread_m_pTransitionFrame), true);
        if (returning)
        {
            auto* trap = module.getOrInsertGlobal("RhpTrapThreads", ir.getInt32Ty());
            auto* flags = ir.CreateLoad(ir.getInt32Ty(), trap, true);
            auto* wait = block(fn, "wait");
            auto* done = block(fn, "done");
            ir.CreateCondBr(ir.CreateIsNotNull(ir.CreateAnd(flags, 1)), wait, done);
            ir.SetInsertPoint(wait);
            auto slow = module.getOrInsertFunction("RhpWaitForGC2", ir.getVoidTy(), ptr);
            ir.CreateCall(slow, frame);
            ir.CreateBr(done);
            ir.SetInsertPoint(done);
        }
        ir.CreateRetVoid();
    }

    // TODO-LLVM: IR copy of the runtime allocation helper, kept in sync by hand; remove once the helper bitcode
    // can be inlined directly. See issue #400.
    // Mirror Runtime/Llvm/AllocFast.cpp. Finalizable and specially aligned objects
    // retain their dedicated helpers. Never advance alloc_ptr on a failing allocation.
    void allocation(StringRef name, bool array)
    {
        Function* helper = module.getFunction(name);
        FunctionType* signature = array ? FunctionType::get(ptr, {ptr, ptr, sizeType}, false)
                                        : FunctionType::get(ptr, {ptr, ptr}, false);
        if ((helper == nullptr) || !helper->isDeclaration() || (helper->getFunctionType() != signature))
        {
            return;
        }
        // Group direct EEType references by physical size. Retarget only the
        // original sites so the specialized slow paths still call the runtime.
        const auto& triple = module.getTargetTriple();
        bool share = (JitConfig.LlvmConsoleOz() != 0) &&
                     (IsHorizonTarget(triple, true) || (JitConfig.LlvmMovableCode() != 0));
        Function* fn = redirect(helper, /* takesThread */ true, /* redirectAll */ true, share);
        if (!array && !compactSizes.empty())
        {
            llvm::DenseMap<unsigned, Function*> stubs;
            for (auto& [call, target] : threadCalls)
            {
                unsigned bytes = (target == fn) ? compactSizes.lookup(call->getArgOperand(1)) : 0;
                if (bytes == 0)
                    continue;
                Function*& stub = stubs[bytes];
                if (stub == nullptr)
                {
                    llvm::IRBuilderBase::InsertPointGuard guard(ir);
                    stub = redirect(helper, /* takesThread */ true, /* redirectAll */ false);
                    allocationBody(helper, stub, false, bytes);
                }
                target = stub;
            }
        }
        allocationBody(helper, fn, array, 0);
    }

    void allocationBody(Function* helper, Function* fn, bool array, unsigned fixedSize)
    {
        Value* mt = fn->getArg(1);
        auto* slow = block(fn, "slow");
        auto* fast = block(fn, "fast");
        // The sizes of strings are constants, so allocating one needs neither the loads nor the multiplication.
        bool isString = helper->getName() == "RhNewString";
        unsigned knownSize = isString ? Offset_STRING_BASE_SIZE : fixedSize;
        Value* bytes = knownSize ? llvm::ConstantInt::get(sizeType, knownSize)
                                 : ir.CreateZExtOrTrunc(ir.CreateLoad(ir.getInt32Ty(), offset(mt, MethodTable_m_uBaseSize)), sizeType);
        // Only non-finalizable objects reach these helpers. EEType sizes
        // still describe the logical layout used by GC series and frozen data.
        if (!fixedSize && JitConfig.JitCompactObjectHeaders() != 0)
            bytes = ir.CreateSub(bytes, llvm::ConstantInt::get(sizeType, TARGET_POINTER_SIZE));
        if (array)
        {
            Value* count = fn->getArg(2);
            // Handle negative counts, large arrays and 32-bit multiplication overflow in the runtime.
            auto* valid = block(fn, "valid");
            ir.CreateCondBr(ir.CreateICmpULE(count, llvm::ConstantInt::get(sizeType, TARGET_POINTER_SIZE == 8 ? INT32_MAX : 0x10000)),
                            valid, slow);
            ir.SetInsertPoint(valid);
            // TODO-LLVM: reads the component size through the flags word; remove once the GC and MethodTable layout
            // support big-endian targets. See issue #396.
            // The component size is the low half of m_uFlags, which a big-endian target stores second.
            Value* component = isString ? ir.getInt16(Offset_STRING_COMPONENT_SIZE)
                                        : ir.CreateTrunc(ir.CreateLoad(ir.getInt32Ty(), offset(mt, MethodTable_m_uFlags)),
                                                         ir.getInt16Ty());
            bytes = ir.CreateAdd(bytes, ir.CreateMul(count, ir.CreateZExt(component, sizeType)));
            Value* rounded = ir.CreateAdd(bytes, llvm::ConstantInt::get(sizeType, TARGET_POINTER_SIZE - 1));
            bytes = ir.CreateAnd(rounded, -TARGET_POINTER_SIZE);
        }

        Value* context = offset(thread(), Thread_m_eeAllocContext + ee_alloc_context_m_rgbAllocContextBuffer);
        Value* allocPtr = offset(context, gc_alloc_context_alloc_ptr);
        Value* obj = ir.CreateLoad(ptr, allocPtr);
        Value* limit = ir.CreateLoad(ptr, offset(context, gc_alloc_context_alloc_limit));
        Value* remaining = ir.CreateSub(ir.CreatePtrToInt(limit, sizeType), ir.CreatePtrToInt(obj, sizeType));
        ir.CreateCondBr(ir.CreateICmpUGE(remaining, bytes), fast, slow);
        ir.SetInsertPoint(fast);
        ir.CreateStore(ir.CreateGEP(ir.getInt8Ty(), obj, bytes), allocPtr);
        ir.CreateStore(mt, obj);
        if (array)
        {
            ir.CreateStore(ir.CreateTruncOrBitCast(fn->getArg(2), ir.getInt32Ty()), offset(obj, Array_m_Length));
        }
        ir.CreateRet(obj);

        ir.SetInsertPoint(slow);
        llvm::SmallVector<Value*, 3> args;
        for (auto& arg : helper->args())
        {
            args.push_back(fn->getArg(arg.getArgNo()));
        }
        ir.CreateRet(ir.CreateCall(helper, args));
    }

    // Tell LLVM that the access is to a known region of memory (see "LlvmMemoryRegion").
    template <typename T>
    T* inRegion(T* access, LlvmMemoryRegion region)
    {
        access->setMetadata(llvm::LLVMContext::MD_tbaa, GetMemoryRegionTag(module.getContext(), region));
        return access;
    }

    // Like the native barriers, which read the bounds and tables without any ordering, these are plain
    // loads: the GC changes them only while the managed threads are suspended, and LLVM can then reuse
    // them within a method between safe points.
    Value* loadTable(StringRef name)
    {
        return inRegion(ir.CreateLoad(ptr, module.getOrInsertGlobal(name, ptr)), LlvmMemoryRegion::GcTable);
    }

    Value* inRange(Value* address, StringRef low, StringRef high)
    {
        Value* first = loadTable(low);
        Value* last = loadTable(high);
        return ir.CreateAnd(ir.CreateICmpUGE(address, first), ir.CreateICmpULT(address, last));
    }

    Value* tableByte(Value* table, Value* address, unsigned shift)
    {
        return ir.CreateGEP(ir.getInt8Ty(), table, ir.CreateLShr(ir.CreatePtrToInt(address, sizeType), shift));
    }

    // TODO-LLVM: IR copy of the runtime write barrier, kept in sync by hand; remove once the helper bitcode
    // can be inlined directly. See issue #400.
    // Keep in sync with Runtime/Llvm/WriteBarrier.inl. In particular write watch must
    // run even for null and old-generation references, before the ephemeral range test.
    void barrier(StringRef name, bool checked)
    {
        Function* helper = module.getFunction(name);
        if ((helper == nullptr) || !helper->isDeclaration() ||
            (helper->getFunctionType() != FunctionType::get(ir.getVoidTy(), {ptr, ptr}, false)))
        {
            return;
        }
        Function* fn = redirectUnlessOptSize(helper);
        Value* dst = fn->getArg(0);
        Value* ref = fn->getArg(1);
        auto* done = block(fn, "done");
        // Publish the object: on weakly ordered targets, its initialization must be visible to
        // any thread that observes the reference. GC references are always pointer-aligned.
        auto store = [&]() {
            return inRegion(ir.CreateAlignedStore(ref, dst, llvm::Align(TARGET_POINTER_SIZE)), LlvmMemoryRegion::Heap);
        };
        llvm::BasicBlock* heap = checked ? block(fn, "heap") : nullptr;
        // A checked destination outside the GC heap, usually the stack, needs no ordering, and a load that follows an
        // ordered store to the same address is slow on arm64. On x86 and x64 a release store is a plain store, so one
        // store before the range test serves both paths.
        bool testFirst = checked && !module.getTargetTriple().isX86();
        if (testFirst)
        {
            auto* other = block(fn, "other");
            ir.CreateCondBr(inRange(dst, "g_lowest_address", "g_highest_address"), heap, other);
            ir.SetInsertPoint(other);
            store();
            ir.CreateBr(done);
            ir.SetInsertPoint(heap);
        }
        store()->setAtomic(llvm::AtomicOrdering::Release);
        if (checked && !testFirst)
        {
            ir.CreateCondBr(inRange(dst, "g_lowest_address", "g_highest_address"), heap, done);
            ir.SetInsertPoint(heap);
        }
#ifdef TARGET_64BIT
        auto* watch = block(fn, "watch");
        auto* mark = block(fn, "mark");
        auto* check = block(fn, "check");
        Value* table = loadTable("g_write_watch_table");
        ir.CreateCondBr(ir.CreateIsNotNull(table), watch, check);
        ir.SetInsertPoint(watch);
        Value* entry = tableByte(table, dst, 12);
        ir.CreateCondBr(ir.CreateIsNull(inRegion(ir.CreateLoad(ir.getInt8Ty(), entry), LlvmMemoryRegion::GcCard)), mark,
                        check);
        ir.SetInsertPoint(mark);
        inRegion(ir.CreateStore(ir.getInt8(0xff), entry), LlvmMemoryRegion::GcCard);
        ir.CreateBr(check);
        ir.SetInsertPoint(check);
#endif
        auto* card = block(fn, "card");
        auto* dirty = block(fn, "dirty");
        ir.CreateCondBr(inRange(ref, "g_ephemeral_low", "g_ephemeral_high"), card, done);
        ir.SetInsertPoint(card);
        Value* cardByte = ir.CreateLShr(ir.CreatePtrToInt(dst, sizeType), Offset_LOG2_CLUMP_SIZE);
        if (JitConfig.JitBigEndian() != 0)
        {
            // TODO-LLVM: swaps the card byte within its word; remove once the GC and MethodTable layout support big-
            // endian targets. See issue #396.
            // The GC reads the card table as uint32_t words with the first card in bit 0, so a
            // big-endian target keeps the card bytes of each word in reverse order.
            cardByte = ir.CreateXor(cardByte, sizeof(uint32_t) - 1);
        }
        Value* address = ir.CreateGEP(ir.getInt8Ty(), loadTable("g_card_table"), cardByte);
        ir.CreateCondBr(ir.CreateICmpEQ(inRegion(ir.CreateLoad(ir.getInt8Ty(), address), LlvmMemoryRegion::GcCard),
                                        ir.getInt8(0xff)),
                        done, dirty);
        ir.SetInsertPoint(dirty);
        inRegion(ir.CreateStore(ir.getInt8(0xff), address), LlvmMemoryRegion::GcCard);
#ifdef TARGET_64BIT
        Value* bundle = tableByte(loadTable("g_card_bundle_table"), dst, 21);
        inRegion(ir.CreateStore(ir.getInt8(0xff), bundle), LlvmMemoryRegion::GcCard);
#endif
        ir.CreateBr(done);
        ir.SetInsertPoint(done);
        ir.CreateRetVoid();
    }

public:
    explicit RuntimeHelpers(SingleThreadedCompilationContext& context)
        : module(context.Module), compactSizes(context.CompactAllocationSizes), ir(module.getContext()),
          ptr(ir.getPtrTy()), sizeType(ir.getIntPtrTy(module.getDataLayout()))
    {
    }

    // Test the cell's own cache inline, as the dispatch stubs of the other platforms do first, and call the
    // resolver only on a miss. The hit then costs one indirect call, where RyuJIT makes one call through the
    // stub of the cell. This also covers the cells of shared generic code, which are loaded from a generic
    // dictionary and cannot get a typed stub. Code optimized for size keeps the single call to the resolver.
    void inlineDispatch()
    {
        Function* resolver = module.getFunction("RhpResolveInterfaceDispatch");
        if (resolver == nullptr)
        {
            return;
        }

        llvm::SmallVector<llvm::CallBase*, 16> sites;
        for (auto* user : resolver->users())
        {
            auto* site = llvm::dyn_cast<llvm::CallBase>(user);
            if ((site != nullptr) && llvm::isa<llvm::CallInst, llvm::InvokeInst>(site) &&
                (site->getCalledFunction() == resolver) && (site->arg_size() == 3) &&
                !site->getFunction()->hasOptSize())
            {
                sites.push_back(site);
            }
        }

        // The ARM9 has no atomic instructions and runs one thread at a time: volatile loads keep the order.
        bool atomic = GetConsoleCpu(module.getTargetTriple()) != ConsoleCpu::Arm9;
        llvm::MDNode* likely = llvm::MDBuilder(module.getContext()).createLikelyBranchWeights();
        llvm::Align alignment(TARGET_POINTER_SIZE);
        for (auto* site : sites)
        {
            Value* obj = site->getArgOperand(1);
            Value* cell = site->getArgOperand(2);
            ir.SetInsertPoint(site);
            // The managed side publishes the code before the type (see "RhpResolveInterfaceDispatch").
            auto* cachedType = ir.CreateAlignedLoad(ptr, cell, alignment);
            auto* type = ir.CreateAlignedLoad(ptr, obj, alignment);
            Instruction* hitEnd;
            Instruction* missEnd;
            llvm::SplitBlockAndInsertIfThenElse(ir.CreateICmpEQ(cachedType, type), site->getIterator(), &hitEnd,
                                                &missEnd, likely);

            ir.SetInsertPoint(hitEnd);
            auto* code = ir.CreateAlignedLoad(ptr, offset(cell, TARGET_POINTER_SIZE), alignment);
            if (atomic)
            {
                cachedType->setAtomic(llvm::AtomicOrdering::Acquire);
            }
            else
            {
                cachedType->setVolatile(true);
                code->setVolatile(true);
            }

            // The resolver call moves to the miss block. Its old block joins the two paths.
            llvm::BasicBlock* join = site->getParent();
            llvm::BasicBlock* miss = missEnd->getParent();
            site->moveBefore(missEnd->getIterator());
            if (auto* invoke = llvm::dyn_cast<llvm::InvokeInst>(site))
            {
                missEnd->eraseFromParent();
                ir.SetInsertPoint(join);
                ir.CreateBr(invoke->getNormalDest());
                invoke->setNormalDest(join);
                invoke->getUnwindDest()->replacePhiUsesWith(join, miss);
            }
            ir.SetInsertPoint(join, join->begin());
            llvm::PHINode* target = ir.CreatePHI(ptr, 2);
            site->replaceAllUsesWith(target);
            target->addIncoming(code, hitEnd->getParent());
            target->addIncoming(site, miss);
            moveExceptionCheckToMiss(target, site, miss);
        }
    }

    // Whether an address is that of the thread's exception flag, see "getOrCreateExceptionThrownAddressValue".
    static bool isExceptionFlag(Value* address)
    {
        auto* intrinsic = llvm::dyn_cast<llvm::IntrinsicInst>(address);
        if ((intrinsic != nullptr) && (intrinsic->getIntrinsicID() == llvm::Intrinsic::threadlocal_address))
        {
            address = intrinsic->getArgOperand(0);
        }
        return llvm::isa<llvm::GlobalVariable>(address) && (address->getName() == "RhpExceptionThrown");
    }

    // With emulated exception handling, the check of the exception flag follows every call that may throw. A hit in
    // the cache of the cell calls nothing, and the flag is always clear before a call, so only a miss needs the check.
    void moveExceptionCheckToMiss(llvm::PHINode* target, llvm::CallBase* site, llvm::BasicBlock* miss)
    {
        llvm::BasicBlock* join = target->getParent();
        auto* flag = llvm::dyn_cast_or_null<llvm::LoadInst>(target->getNextNode());
        auto* check = (flag != nullptr) ? llvm::dyn_cast_or_null<llvm::ICmpInst>(flag->getNextNode()) : nullptr;
        auto* branch = (check != nullptr) ? llvm::dyn_cast_or_null<llvm::BranchInst>(check->getNextNode()) : nullptr;
        if ((branch == nullptr) || !branch->isConditional() || (branch->getCondition() != check) ||
            (check->getPredicate() != llvm::CmpInst::ICMP_NE) || (check->getOperand(0) != flag) ||
            !flag->hasOneUse() || !check->hasOneUse() || !isExceptionFlag(flag->getPointerOperand()))
        {
            return;
        }

        llvm::BasicBlock* unwind = branch->getSuccessor(0);
        llvm::BasicBlock* normal = branch->getSuccessor(1);
        if (unwind == normal)
        {
            return;
        }
        for (llvm::PHINode& phi : unwind->phis())
        {
            if (phi.getIncomingValueForBlock(join) == target)
            {
                return;
            }
        }

        Instruction* missEnd = miss->getTerminator();
        flag->moveBefore(missEnd->getIterator());
        check->moveBefore(missEnd->getIterator());
        ir.SetInsertPoint(missEnd);
        ir.CreateCondBr(check, unwind, join, branch->getMetadata(llvm::LLVMContext::MD_prof));
        missEnd->eraseFromParent();
        unwind->replacePhiUsesWith(join, miss);
        ir.SetInsertPoint(branch);
        ir.CreateBr(normal);
        branch->eraseFromParent();
    }

    // The array element store helper ("TypeCast.StelemRef") tests for a null store and for an element type that
    // matches the type of the stored object exactly, before it falls back to the cast cache. Do the same inline,
    // so that the common stores need neither a call nor a frame, and let the helper handle everything else,
    // including the null array and the index out of range that it throws for.
    // TODO-LLVM: IR copy of the fast paths of the managed helper, kept in sync by hand; remove once the helper
    // bitcode can be inlined directly. See issue #400.
    // Keep in sync with "StelemRef" in Runtime.Base\src\System\Runtime\TypeCast.cs.
    void arrayElementStore()
    {
        Function* helper = module.getFunction("S_P_CoreLib_System_Runtime_TypeCast__StelemRef");
        Function* assign = module.getFunction("RhpAssignRef.inline");
        // The inlined fast path adds code to every array element store, which a WebAssembly module pays for
        // in size, while its call is cheap there.
        if (module.getTargetTriple().isWasm() || (helper == nullptr) || (assign == nullptr) || (helper->arg_size() != 4) ||
            !helper->getReturnType()->isVoidTy() || !helper->getArg(0)->getType()->isPointerTy() ||
            !helper->getArg(1)->getType()->isPointerTy() || (helper->getArg(2)->getType() != sizeType) ||
            !helper->getArg(3)->getType()->isPointerTy())
        {
            return;
        }

        // The method table of "object[]" of this image, which any object can be stored into.
        Value* objectArrayType = module.getOrInsertGlobal("__MethodTable___Array<Object>", ir.getInt8Ty());
        Function* fn = redirectUnlessOptSize(helper);
        fn->setAttributes(helper->getAttributes());
        fn->addFnAttr(llvm::Attribute::AlwaysInline);
        fn->setCallingConv(helper->getCallingConv());
        Value* shadowStack = fn->getArg(0);
        Value* array = fn->getArg(1);
        Value* index = fn->getArg(2);
        Value* obj = fn->getArg(3);

        auto* slow = block(fn, "slow");
        auto* bounds = block(fn, "bounds");
        auto* storeNull = block(fn, "storenull");
        auto* typed = block(fn, "typed");
        auto* notExact = block(fn, "notexact");
        auto* write = block(fn, "write");
        llvm::MDNode* likely = llvm::MDBuilder(module.getContext()).createLikelyBranchWeights();
        llvm::Align align(TARGET_POINTER_SIZE);

        ir.CreateCondBr(ir.CreateIsNotNull(array), bounds, slow, likely);
        ir.SetInsertPoint(bounds);
        Value* length = inRegion(ir.CreateLoad(ir.getInt32Ty(), offset(array, Array_m_Length)), LlvmMemoryRegion::Heap);
        Value* element = ir.CreateGEP(ptr, offset(array, 2 * TARGET_POINTER_SIZE), index);
        auto* nullCheck = block(fn, "nullcheck");
        ir.CreateCondBr(ir.CreateICmpULT(index, ir.CreateZExt(length, sizeType)), nullCheck, slow, likely);
        ir.SetInsertPoint(nullCheck);
        ir.CreateCondBr(ir.CreateIsNull(obj), storeNull, typed);

        ir.SetInsertPoint(storeNull);
        inRegion(ir.CreateAlignedStore(llvm::Constant::getNullValue(ptr), element, align), LlvmMemoryRegion::Heap);
        ir.CreateRetVoid();

        ir.SetInsertPoint(typed);
        // A method table never changes. The loads from the objects are not marked as invariant: LLVM could move them
        // past a collection, see "isImmutableMemory".
        Value* arrayType = inRegion(ir.CreateLoad(ptr, array), LlvmMemoryRegion::Heap);
        // "RelatedParameterType" follows the flags and the base size of the method table.
        auto* elementType = ir.CreateLoad(ptr, offset(arrayType, 8));
        elementType->setMetadata(llvm::LLVMContext::MD_invariant_load, llvm::MDNode::get(module.getContext(), {}));
        inRegion(elementType, LlvmMemoryRegion::Heap);
        Value* objType = inRegion(ir.CreateLoad(ptr, obj), LlvmMemoryRegion::Heap);
        ir.CreateCondBr(ir.CreateICmpEQ(elementType, objType), write, notExact, likely);

        ir.SetInsertPoint(notExact);
        ir.CreateCondBr(ir.CreateICmpEQ(arrayType, objectArrayType), write, slow);

        ir.SetInsertPoint(write);
        ir.CreateCall(assign, {element, obj});
        ir.CreateRetVoid();

        ir.SetInsertPoint(slow);
        llvm::CallInst* call = ir.CreateCall(helper, {shadowStack, array, index, obj});
        call->setCallingConv(helper->getCallingConv());
        ir.CreateRetVoid();
    }

    void emit()
    {
        dispatch();
#ifdef TARGET_64BIT
        if (module.getTargetTriple().isOSWindows() && module.getTargetTriple().isX86())
        {
            reverseTransition();
            reverseTransitionReturn();
        }
#endif
        Function* elementStore = module.getFunction("S_P_CoreLib_System_Runtime_TypeCast__StelemRef");
        if (elementStore != nullptr)
        {
            // The inline element store needs the inline barrier even where nothing else calls it.
            module.getOrInsertFunction("RhpAssignRef", FunctionType::get(ir.getVoidTy(), {ptr, ptr}, false));
        }
        barrier("RhpAssignRef", false);
        barrier("RhpCheckedAssignRef", true);
        arrayElementStore();
        // The Windows x86 runtime uses fastcall for the GC wait helper.
        if (!(module.getTargetTriple().isOSWindows() && (TARGET_POINTER_SIZE == 4)))
        {
            transition("RhpPInvoke", false);
            transition("RhpPInvokeReturn", true);
        }
        allocation("RhpNewFast", false);
        allocation("RhpNewArrayFast", true);
        allocation("RhpNewPtrArrayFast", true);
        allocation("RhNewString", true);
        if (hasShadowStackHeader())
        {
            findReversePInvokes();
            useShadowStackHeader();
        }
        passThread();
    }
};
}

void SingleThreadedCompilationContext::InlineRuntimeHelpers()
{
    RuntimeHelpers(*this).emit();
}

void SingleThreadedCompilationContext::InlineInterfaceDispatch()
{
    RuntimeHelpers(*this).inlineDispatch();
}

//------------------------------------------------------------------------
// weightRowCounters: Find the tests of a loop that end a run of its iterations, and say that they rarely do.
//
// Arguments:
//    loop    - A loop with an inner loop
//    loops   - The loops of its function
//    domTree - The dominator tree of its function
//
// Return Value:
//    The block that the first such test goes to for the next row of the run, or null if the loop has no such test.
//
// Notes:
//    A loop over rows that are stored in chunks is one loop: "if (++row < count) { ... } else { find the next chunk;
//    row = 0; count = ...; }". LLVM takes both paths for equally likely, and the weights of "AlignTightLoops" make the
//    loop that finds the next chunk much hotter than the path from row to row. Its values then get the registers, and
//    those of the rows go to the stack and back on every iteration.
//    The test is the end of a loop over the rows of one chunk: one path steps the counter, and the other one resets it.
//    A filter on the rows can have a counter of its own, which it steps after the test for the next chunk. A new chunk
//    resets that one as well.
//
static llvm::BasicBlock* weightRowCounters(llvm::Loop*                loop,
                                           const llvm::LoopInfo&      loops,
                                           const llvm::DominatorTree& domTree)
{
    // More than the number of iterations that the weights of "AlignTightLoops" give a loop on the other path.
    const uint32_t ROW_WEIGHT = 4096;

    llvm::BasicBlock* nextRow = nullptr;
    llvm::SmallVector<llvm::BasicBlockEdge, 2> runEnds;
    for (llvm::BasicBlock* block : loop->blocks())
    {
        auto* branch = llvm::dyn_cast<llvm::BranchInst>(block->getTerminator());
        if ((branch == nullptr) || !branch->isConditional() ||
            (branch->getSuccessor(0) == branch->getSuccessor(1)) ||
            (branch->getMetadata(llvm::LLVMContext::MD_prof) != nullptr))
        {
            continue;
        }

        // A run up to a constant can be short, and so can one up to a certain value, such as a group of digits.
        auto* test = llvm::dyn_cast<llvm::ICmpInst>(branch->getCondition());
        if ((test == nullptr) || test->isEquality() || llvm::isa<llvm::Constant>(test->getOperand(1)))
        {
            continue;
        }

        for (Value* counter : test->operands())
        {
            auto* step = llvm::dyn_cast<llvm::BinaryOperator>(counter);
            if ((step == nullptr) || (step->getOpcode() != Instruction::Add) ||
                !llvm::isa<llvm::ConstantInt>(step->getOperand(1)))
            {
                continue;
            }
            auto* start = llvm::dyn_cast<llvm::PHINode>(step->getOperand(0));
            if ((start == nullptr) || (loops.getLoopFor(start->getParent()) != loop))
            {
                continue;
            }

            // Look at each value that the next iteration can start with, and at the path that it comes from.
            llvm::BasicBlockEdge edges[] = {{block, branch->getSuccessor(0)}, {block, branch->getSuccessor(1)}};
            bool resets[2] = {};
            bool steps[2] = {};
            bool isRun = true;
            llvm::SmallPtrSet<llvm::PHINode*, 8> visited{start};
            llvm::SmallVector<llvm::PHINode*, 8> worklist{start};
            while (!worklist.empty() && isRun)
            {
                llvm::PHINode* phi = worklist.pop_back_val();
                for (unsigned i = 0; i < phi->getNumIncomingValues(); i++)
                {
                    Value* value = phi->getIncomingValue(i);
                    if (!loop->contains(phi->getIncomingBlock(i)))
                    {
                        continue;
                    }
                    auto* merge = llvm::dyn_cast<llvm::PHINode>(value);
                    if ((merge != nullptr) && loop->contains(merge))
                    {
                        if (visited.insert(merge).second)
                        {
                            worklist.push_back(merge);
                        }
                        continue;
                    }

                    llvm::Use& use = phi->getOperandUse(i);
                    bool isAfter[] = {domTree.dominates(edges[0], use), domTree.dominates(edges[1], use)};
                    for (int j = 0; j < 2; j++)
                    {
                        resets[j] |= isAfter[j] && (value != counter);
                        steps[j] |= isAfter[j] && (value == counter);
                    }
                    isRun &= isAfter[0] || isAfter[1] || (value == counter) ||
                             llvm::any_of(runEnds, [&](const llvm::BasicBlockEdge& runEnd) {
                                 return domTree.dominates(runEnd, use);
                             });
                }
            }

            if (isRun && (resets[0] != resets[1]) && steps[resets[0] ? 1 : 0])
            {
                uint32_t weights[] = {resets[0] ? 1u : ROW_WEIGHT, resets[0] ? ROW_WEIGHT : 1u};
                branch->setMetadata(llvm::LLVMContext::MD_prof,
                                    llvm::MDBuilder(branch->getContext()).createBranchWeights(weights));
                nextRow = (nextRow == nullptr) ? branch->getSuccessor(resets[0] ? 1 : 0) : nextRow;
                runEnds.push_back(edges[resets[0] ? 0 : 1]);
                break;
            }
        }
    }
    return nextRow;
}

//------------------------------------------------------------------------
// hasShortRowPaths: Does a loop over rows do most of its work for a row on paths that only some rows take?
//
// Arguments:
//    loop    - The loop over rows
//    nextRow - The block that "weightRowCounters" returned for it
//    loops   - The loops of its function
//    domTree - The dominator tree of its function
//
static bool hasShortRowPaths(llvm::Loop*                loop,
                             llvm::BasicBlock*          nextRow,
                             const llvm::LoopInfo&      loops,
                             const llvm::DominatorTree& domTree)
{
    // Find the blocks from the test of the counter to the next iteration, and the last one that every row gets to.
    llvm::BasicBlock* header = loop->getHeader();
    llvm::BasicBlock* last   = nullptr;
    llvm::SmallPtrSet<llvm::BasicBlock*, 16> visited{nextRow};
    llvm::SmallVector<llvm::BasicBlock*, 16> worklist{nextRow};
    while (!worklist.empty())
    {
        llvm::BasicBlock* block = worklist.pop_back_val();
        if (loops.getLoopFor(block) != loop)
        {
            return false;
        }
        for (llvm::BasicBlock* successor : llvm::successors(block))
        {
            if (successor == header)
            {
                last = (last == nullptr) ? block : domTree.findNearestCommonDominator(last, block);
            }
            else if (loop->contains(successor) && visited.insert(successor).second)
            {
                worklist.push_back(successor);
            }
        }
    }
    if (last == nullptr)
    {
        return false;
    }

    unsigned everyRow = 0;
    unsigned someRows = 0;
    for (llvm::BasicBlock* block : loop->blocks())
    {
        bool isEveryRow = domTree.dominates(block, last);
        if (!isEveryRow && !visited.contains(block))
        {
            continue;
        }

        bool     hasCall      = false;
        unsigned instructions = 0;
        for (llvm::Instruction& inst : *block)
        {
            auto* call = llvm::dyn_cast<llvm::CallBase>(&inst);
            hasCall |= (call != nullptr) && !llvm::isa<llvm::IntrinsicInst>(call) && !call->isInlineAsm();
            instructions += !llvm::isa<llvm::PHINode, llvm::GetElementPtrInst, llvm::CastInst>(inst);
        }
        if (isEveryRow)
        {
            everyRow += instructions;
        }
        else if (!hasCall)
        {
            someRows += instructions;
        }
    }
    return someRows >= everyRow;
}

//------------------------------------------------------------------------
// AlignTightLoops: Align the innermost loops that make no calls on every iteration to 32 bytes, and short ones to 64.
//
// Notes:
//    The speed of a loop that is a few instructions long depends on where it starts: the same loop can run 50%
//    slower when it straddles the boundary of the instruction fetch window of the CPU. LLVM aligns loops to at
//    most 16 bytes, and not always. The JIT of the CLR aligns hot loops to 32 bytes for the same reason. Loops
//    with a call on every iteration run for longer than the fetch of their instructions.
//    A loop of a few instructions can also take up to 70% longer if it crosses a cache line of 64 bytes, which 32
//    bytes leave to chance. Only loops that fit in a line are worth the padding to its start, and loops over rows
//    whose work is on several short paths: a row takes up to 50% longer if its path crosses into another line.
//
void SingleThreadedCompilationContext::AlignTightLoops()
{
    // The engine places the code of a WebAssembly module, but its loops need the weights below too. They make a module up
    // to 0.8% larger, and only the profile that comes with OptimizationPreference=Speed keeps loops from being vectorized.
    bool isX86 = Module.getTargetTriple().isX86();
    if (!isX86 && (!Module.getTargetTriple().isWasm() || !OptimizeForSpeed))
    {
        return;
    }

    llvm::LLVMContext& context = Module.getContext();
    auto createAlignment = [&](unsigned bytes) {
        llvm::Metadata* align[] = {llvm::MDString::get(context, "llvm.loop.align"),
                                   llvm::ConstantAsMetadata::get(
                                       llvm::ConstantInt::get(llvm::Type::getInt32Ty(context), bytes))};
        return llvm::MDNode::get(context, align);
    };
    llvm::MDNode* alignment = createAlignment(32);
    llvm::MDNode* shortAlignment = createAlignment(64);
    auto setAlignment = [&context](llvm::Loop* loop, llvm::MDNode* bytes) {
        llvm::MDNode* loopId = llvm::MDNode::getDistinct(context, {nullptr, bytes});
        loopId->replaceOperandWith(0, loopId);
        loop->setLoopID(loopId);
    };

    for (Function& function : Module)
    {
        if (function.isDeclaration())
        {
            continue;
        }

        llvm::DominatorTree domTree(function);
        llvm::LoopInfo loops(domTree);
        for (llvm::Loop* loop : loops.getLoopsInPreorder())
        {
            if (!loop->isInnermost())
            {
                llvm::BasicBlock* nextRow = weightRowCounters(loop, loops, domTree);
                if ((nextRow != nullptr) && isX86 && !function.hasOptSize() && (loop->getLoopID() == nullptr) &&
                    hasShortRowPaths(loop, nextRow, loops, domTree))
                {
                    setAlignment(loop, shortAlignment);
                }
                continue;
            }
            if (loop->getLoopID() != nullptr)
            {
                continue;
            }

            llvm::BasicBlock* latch = loop->getLoopLatch();
            if (latch == nullptr)
            {
                continue;
            }

            bool hasCalls = false;
            unsigned instructions = 0;
            for (llvm::BasicBlock* block : loop->blocks())
            {
                // A call that the loop does not make on every iteration, such as the slow path of a GC poll or of
                // an inlined method, leaves the loop as short as it is without it.
                if (AlignLoopsWithRareCalls && !domTree.dominates(block, latch))
                {
                    continue;
                }
                for (llvm::Instruction& inst : *block)
                {
                    auto* call = llvm::dyn_cast<llvm::CallBase>(&inst);
                    hasCalls |= (call != nullptr) && !llvm::isa<llvm::IntrinsicInst>(call) && !call->isInlineAsm();
                    // Addresses and casts mostly become part of the instruction that uses them.
                    instructions += !llvm::isa<llvm::PHINode, llvm::GetElementPtrInst, llvm::CastInst>(inst);
                }
            }
            if (hasCalls)
            {
                continue;
            }

            if (isX86)
            {
                bool isShort = (instructions <= 16) && !function.hasOptSize();
                setAlignment(loop, isShort ? shortAlignment : alignment);
            }

            // LLVM only pads the entry of a loop that it expects to run for some time, unlike the loop "align"
            // metadata suggests. The static estimate of the JIT for a loop that tests for a value in memory is a
            // few iterations, and it can even take the body for a block that never runs. Say that the branches
            // of the loop go on with it, unless the JIT is certain that they do. The vectorized loop gets the
            // estimate divided by the number of elements it handles at once, up to 32 on these targets, and it
            // has to stay hot as well. LLVM also doesn't vectorize a loop at all if the estimate, or the profile of
            // the library methods, says that it runs a few times.
            for (llvm::BasicBlock* block : loop->blocks())
            {
                auto* condBranch = llvm::dyn_cast<llvm::BranchInst>(block->getTerminator());
                if ((condBranch == nullptr) || !condBranch->isConditional() ||
                    (loop->contains(condBranch->getSuccessor(0)) == loop->contains(condBranch->getSuccessor(1))))
                {
                    continue;
                }

                bool     continuesOnTrue = loop->contains(condBranch->getSuccessor(0));
                uint64_t trueWeight      = 1;
                uint64_t falseWeight     = 1;
                if (llvm::MDNode* prof = condBranch->getMetadata(llvm::LLVMContext::MD_prof))
                {
                    if (prof->getNumOperands() == 3)
                    {
                        trueWeight  = llvm::mdconst::extract<llvm::ConstantInt>(prof->getOperand(1))->getZExtValue();
                        falseWeight = llvm::mdconst::extract<llvm::ConstantInt>(prof->getOperand(2))->getZExtValue();
                    }
                }
                uint64_t continueWeight = continuesOnTrue ? trueWeight : falseWeight;
                uint64_t exitWeight     = continuesOnTrue ? falseWeight : trueWeight;
                if (continueWeight < 127 * exitWeight)
                {
                    uint32_t weights[] = {continuesOnTrue ? 255u : 1u, continuesOnTrue ? 1u : 255u};
                    condBranch->setMetadata(llvm::LLVMContext::MD_prof,
                                            llvm::MDBuilder(context).createBranchWeights(weights));
                }
            }
        }
    }
}
