// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef LLVM_INTRINSIC_RECIPES_H
#define LLVM_INTRINSIC_RECIPES_H

// LLVM's parser headers narrow container sizes to unsigned on 64-bit hosts.
#pragma warning(push)
#pragma warning(disable : 4267)
#include "llvm/ADT/DenseMap.h"
#include "llvm/AsmParser/Parser.h"
#include "llvm/IR/IRBuilder.h"
#include "llvm/IR/Intrinsics.h"
#include "llvm/IR/Module.h"
#include "llvm/Support/SourceMgr.h"
#include "llvm/Support/raw_ostream.h"
#pragma warning(pop)

#include <algorithm>
#include <iterator>

namespace
{
struct IntrinsicRecipeEntry
{
    const char* name;
    unsigned    recipe;
};

static const IntrinsicRecipeEntry* findIntrinsicRecipe(llvm::ArrayRef<IntrinsicRecipeEntry> entries, llvm::StringRef op)
{
    auto entry = std::lower_bound(entries.begin(), entries.end(), op,
                                  [](const IntrinsicRecipeEntry& entry, llvm::StringRef name) {
                                      return llvm::StringRef(entry.name) < name;
                                  });
    return entry == entries.end() || op != entry->name ? nullptr : entry;
}
}

// Each recipe is a void function over caller-provided storage. Cloning the
// instructions lets LLVM optimize the operands together with the caller.
static llvm::Value* emitIntrinsicRecipe(llvm::IRBuilder<>& builder, llvm::StringRef ir, llvm::ArrayRef<llvm::Value*> args)
{
    llvm::LLVMContext& context = builder.getContext();
    llvm::SMDiagnostic parseError;
    auto recipeModule = llvm::parseAssemblyString(ir, parseError, context);
    if (recipeModule == nullptr)
    {
        parseError.print("LLVM intrinsic", llvm::errs());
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
        continueBlock = llvm::BasicBlock::Create(context, "intrinsic.cont", target, insertion->getNextNode());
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
        values[&block] = llvm::BasicBlock::Create(context, "intrinsic", target, continueBlock);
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
                    llvm_unreachable("Intrinsic recipes may call only LLVM intrinsics");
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

#endif // LLVM_INTRINSIC_RECIPES_H
