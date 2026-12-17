// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef LLVM_ADVSIMD_H
#define LLVM_ADVSIMD_H

#include "llvm/ADT/DenseMap.h"
#include "llvm/AsmParser/Parser.h"
#include "llvm/IR/IRBuilder.h"
#include "llvm/IR/Intrinsics.h"
#include "llvm/IR/Module.h"
#include "llvm/Support/SourceMgr.h"
#include "llvm/Support/raw_ostream.h"

#include <algorithm>
#include <iterator>

namespace
{
struct AdvSimdRecipeEntry
{
    const char* name;
    unsigned    recipe;
};

#include "llvmadvsimdrecipes.inl"
}

// Each recipe is a void function over caller-provided storage. Cloning the
// instructions into the current function avoids a native call and lets LLVM
// optimize vector values and constant indexes across the managed call site.
static llvm::Value* lowerAdvSimd(llvm::IRBuilder<>& builder, llvm::StringRef op, llvm::ArrayRef<llvm::Value*> args)
{
    const auto* end = std::end(AdvSimdRecipeEntries);
    const auto* entry = std::lower_bound(std::begin(AdvSimdRecipeEntries), end, op,
                                         [](const AdvSimdRecipeEntry& entry, llvm::StringRef name) {
                                             return llvm::StringRef(entry.name) < name;
                                         });
    if (entry == end || op != entry->name)
    {
        return nullptr;
    }

    llvm::LLVMContext& context = builder.getContext();
    llvm::SMDiagnostic parseError;
    auto recipeModule = llvm::parseAssemblyString(AdvSimdRecipes[entry->recipe], parseError, context);
    if (recipeModule == nullptr)
    {
        parseError.print("AdvSimd", llvm::errs());
        return nullptr;
    }
    llvm::Function* recipe = recipeModule->getFunction("recipe");
    if (recipe->arg_size() != args.size())
    {
        return nullptr;
    }

    llvm::DenseMap<const llvm::Value*, llvm::Value*> values;
    for (llvm::Argument& arg : recipe->args())
    {
        llvm::Value* value = args[arg.getArgNo()];
        values[&arg] = value == nullptr ? llvm::PoisonValue::get(arg.getType()) : value;
    }

    llvm::BasicBlock* insertion     = builder.GetInsertBlock();
    llvm::Function*   target        = insertion->getParent();
    llvm::BasicBlock* continueBlock = nullptr;
    if (recipe->size() != 1)
    {
        continueBlock = llvm::BasicBlock::Create(context, "advsimd.cont", target, insertion->getNextNode());
        if (builder.GetInsertPoint() != insertion->end())
        {
            continueBlock->splice(continueBlock->end(), insertion, builder.GetInsertPoint(), insertion->end());
            if (continueBlock->getTerminator() != nullptr)
            {
                continueBlock->replaceSuccessorsPhiUsesWith(insertion, continueBlock);
            }
            builder.SetInsertPoint(insertion);
        }
    }
    values[&recipe->getEntryBlock()] = insertion;
    for (llvm::BasicBlock& block : llvm::drop_begin(*recipe))
    {
        values[&block] = llvm::BasicBlock::Create(context, "advsimd", target, continueBlock);
    }

    llvm::SmallVector<llvm::Instruction*, 16> instructions;
    for (llvm::BasicBlock& block : *recipe)
    {
        if (&block != &recipe->getEntryBlock())
        {
            builder.SetInsertPoint(llvm::cast<llvm::BasicBlock>(values.lookup(&block)));
        }
        for (llvm::Instruction& inst : block)
        {
            if (llvm::isa<llvm::ReturnInst>(inst))
            {
                if (continueBlock != nullptr)
                {
                    builder.CreateBr(continueBlock);
                }
                continue;
            }
            llvm::Instruction* cloned = builder.Insert(inst.clone());
            instructions.push_back(cloned);
            values[&inst] = cloned;
        }
    }

    llvm::Module* targetModule = target->getParent();
    for (llvm::Instruction* cloned : instructions)
    {
        for (llvm::Use& operand : cloned->operands())
        {
            llvm::Value* value = operand.get();
            if (auto* declaration = llvm::dyn_cast<llvm::Function>(value))
            {
                llvm::SmallVector<llvm::Type*, 4> overloads;
                if (!llvm::Intrinsic::getIntrinsicSignature(declaration, overloads))
                {
                    llvm_unreachable("AdvSimd recipes may call only LLVM intrinsics");
                }
                operand = llvm::Intrinsic::getOrInsertDeclaration(targetModule, declaration->getIntrinsicID(), overloads);
            }
            else if (llvm::Value* mapped = values.lookup(value))
            {
                operand = mapped;
            }
        }
        if (auto* phi = llvm::dyn_cast<llvm::PHINode>(cloned))
        {
            for (unsigned i = 0; i < phi->getNumIncomingValues(); i++)
            {
                phi->setIncomingBlock(i, llvm::cast<llvm::BasicBlock>(values.lookup(phi->getIncomingBlock(i))));
            }
        }
    }

    if (continueBlock != nullptr)
    {
        builder.SetInsertPoint(continueBlock, continueBlock->begin());
    }
    return instructions.empty() ? nullptr : instructions.back();
}

#endif // LLVM_ADVSIMD_H
