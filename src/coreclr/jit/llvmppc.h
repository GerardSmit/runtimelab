// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

#include "llvm/IR/InlineAsm.h"
#include "llvm/IR/IRBuilder.h"

// The 750 backend has no paired-single register class. Keep both halves
// inside one asm block, including all loads before any (possibly aliasing)
// stores. GQR0 holds the SDK's default two-float format.
static void TryPairedSingle(llvm::StoreInst* store)
{
    using namespace llvm;
    auto* type = FixedVectorType::get(Type::getFloatTy(store->getContext()), 4);
    if (!store->isSimple() || store->getValueOperand()->getType() != type)
        return;

    // Accept a straight-line expression of two vector loads. Each value
    // uses two of the fourteen volatile floating-point registers.
    SmallVector<Instruction*, 7> values;
    Instruction* first = store->getPrevNode();
    while (first && values.size() < 5 && first->getType() == type && first->hasMetadata("naot.paired") &&
           (first->getOpcode() == Instruction::FAdd || first->getOpcode() == Instruction::FSub ||
            first->getOpcode() == Instruction::FMul))
    {
        values.push_back(first);
        first = first->getPrevNode();
    }
    auto* right = dyn_cast_or_null<LoadInst>(first);
    auto* left = right ? dyn_cast_or_null<LoadInst>(right->getPrevNode()) : nullptr;
    if (values.empty() || !left || !left->isSimple() || !right->isSimple() ||
        left->getType() != type || right->getType() != type || store->getValueOperand() != values.front())
        return;

    values.push_back(right);
    values.push_back(left);
    std::reverse(values.begin(), values.end());
    // No intermediate value can escape to the join block.
    for (auto* value : values)
    {
        for (auto* user : value->users())
        {
            if (user != store && !is_contained(values, user))
                return;
        }
    }

    // LLVM MC does not recognize Gekko mnemonics. The b constraint excludes
    // r0, which would mean a zero base address in psq_l and psq_st.
    std::string code;
    std::string constraints = "b,b,b,~{memory}";
    for (unsigned i = 0; i < values.size() * 2; i++)
        constraints += ",~{f" + std::to_string(i) + "}";
    for (unsigned half = 0; half < 2; half++)
    {
        for (unsigned i = 0; i < values.size(); i++)
        {
            unsigned dst = (i * 2 + half) << 21;
            if (i < 2)
            {
                code += ".long " + std::to_string(0xe0000000 | dst | (half * 8)) +
                        " | ($" + std::to_string(i) + " << 16)\n"; // psq_l
                continue;
            }

            auto* op = values[i];
            unsigned a = static_cast<unsigned>(llvm::find(values, op->getOperand(0)) - values.begin());
            unsigned b = static_cast<unsigned>(llvm::find(values, op->getOperand(1)) - values.begin());
            if (a >= i || b >= i)
                return;
            unsigned word = dst | ((a * 2 + half) << 16);
            unsigned rhs = b * 2 + half;
            if (op->getOpcode() == Instruction::FMul)
                word |= 0x10000032 | (rhs << 6); // ps_mul
            else
                word |= (op->getOpcode() == Instruction::FAdd ? 0x1000002a : 0x10000028) | (rhs << 11);
            code += ".long " + std::to_string(word) + "\n";
        }
    }
    for (unsigned half = 0; half < 2; half++)
    {
        unsigned src = ((static_cast<unsigned>(values.size()) - 1) * 2 + half) << 21;
        code += ".long " + std::to_string(0xf0000000 | src | (half * 8)) + " | ($2 << 16)\n"; // psq_st
    }

    // LoadUnsafe and StoreUnsafe allow unaligned addresses. Quantized
    // float accesses require word alignment, so keep the original path.
    Value* args[] = {left->getPointerOperand(), right->getPointerOperand(), store->getPointerOperand()};
    IRBuilder<> builder(left);
    if (llvm::any_of(args, [&](Value* arg) { return arg->getType() != builder.getPtrTy(); }))
        return;
    Value* bits = builder.getInt32(0);
    for (auto* arg : args)
        bits = builder.CreateOr(bits, builder.CreatePtrToInt(arg, builder.getInt32Ty()));
    Value* aligned = builder.CreateIsNull(builder.CreateAnd(bits, builder.getInt32(3)));
    BasicBlock* entry = left->getParent();
    BasicBlock* slow = entry->splitBasicBlock(left);
    BasicBlock* done = slow->splitBasicBlock(store->getNextNode());
    BasicBlock* fast = BasicBlock::Create(store->getContext(), "paired", entry->getParent(), slow);
    entry->getTerminator()->eraseFromParent();
    builder.SetInsertPoint(entry);
    builder.CreateCondBr(aligned, fast, slow);
    builder.SetInsertPoint(fast);
    auto* ptr = builder.getPtrTy();
    auto* signature = FunctionType::get(builder.getVoidTy(), {ptr, ptr, ptr}, false);
    builder.CreateCall(InlineAsm::get(signature, code, constraints, true), args);
    builder.CreateBr(done);
}

static void LowerPairedSingles(llvm::Module& module)
{
    // Splitting the block invalidates instruction iteration.
    llvm::SmallVector<llvm::StoreInst*> stores;
    for (auto& function : module)
    {
        for (auto& block : function)
        {
            for (auto& inst : block)
            {
                auto* store = llvm::dyn_cast<llvm::StoreInst>(&inst);
                auto* op = store ? llvm::dyn_cast<llvm::BinaryOperator>(store->getValueOperand()) : nullptr;
                if (op && op->hasMetadata("naot.paired"))
                    stores.push_back(store);
            }
        }
    }
    for (auto* store : stores)
        TryPairedSingle(store);
}
