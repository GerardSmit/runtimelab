// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef LLVM_ADVSIMD_H
#define LLVM_ADVSIMD_H

#include "llvmrecipes.h"

namespace
{
using AdvSimdRecipeEntry = IntrinsicRecipeEntry;
#include "llvmadvsimdrecipes.inl"
}

static llvm::Value* lowerAdvSimd(llvm::IRBuilder<>& builder, llvm::StringRef op, llvm::ArrayRef<llvm::Value*> args)
{
    auto* entry = findIntrinsicRecipe(AdvSimdRecipeEntries, op);
    return entry == nullptr ? nullptr : emitIntrinsicRecipe(builder, AdvSimdRecipes[entry->recipe], args);
}

#endif // LLVM_ADVSIMD_H
