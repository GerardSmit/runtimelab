// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef LLVM_SVE_H
#define LLVM_SVE_H

#include "llvmrecipes.h"

namespace
{
#include "llvmsverecipes.inl"
}

static bool sveUsesFfr(llvm::StringRef op)
{
    return op.contains("Ffr") || op.contains("FirstFaulting") || op.contains("NonFaulting");
}

// The caller must guarantee that SVE vector length is 128 bits, as the
// managed Vector<T> slots, tuple strides and saved FFR are all 16 bytes.
static llvm::Value* lowerSve(llvm::IRBuilder<>& builder, llvm::StringRef op, llvm::ArrayRef<llvm::Value*> args)
{
    const auto* entry = findIntrinsicRecipe(SveEntries, op);
    if (entry == nullptr)
    {
        return nullptr;
    }

    unsigned start = SveOffsets[entry->recipe];
    unsigned end = SveOffsets[entry->recipe + 1];
    if (end == start + 1)
    {
        return emitIntrinsicRecipe(builder, SveFragments[start], args);
    }

    std::string ir;
    for (unsigned index = start; index < end; index++)
    {
        ir += SveFragments[index];
    }
    return emitIntrinsicRecipe(builder, ir, args);
}

#endif // LLVM_SVE_H
