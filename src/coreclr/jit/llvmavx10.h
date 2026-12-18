// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef LLVM_AVX10_H
#define LLVM_AVX10_H

#include "llvmavx512.h"

namespace
{
struct IntrinsicRecipeAlias
{
    const char* name;
    const char* target;
};

#include "llvmavx10recipes.inl"
}

static llvm::Value* lowerAvx10(llvm::IRBuilder<>& builder, llvm::StringRef op, llvm::ArrayRef<llvm::Value*> args)
{
    if (const auto* entry = findIntrinsicRecipe(Avx10Entries, op))
    {
        unsigned start = Avx10Offsets[entry->recipe];
        unsigned end = Avx10Offsets[entry->recipe + 1];
        if (end == start + 1)
        {
            return emitIntrinsicRecipe(builder, Avx10Fragments[start], args);
        }

        std::string ir;
        for (unsigned index = start; index < end; index++)
        {
            ir += Avx10Fragments[index];
        }
        return emitIntrinsicRecipe(builder, ir, args);
    }

    auto alias = std::lower_bound(std::begin(Avx10Aliases), std::end(Avx10Aliases), op,
                                  [](const IntrinsicRecipeAlias& entry, llvm::StringRef name) {
                                      return llvm::StringRef(entry.name) < name;
                                  });
    return alias != std::end(Avx10Aliases) && op == alias->name ? lowerAvx512(builder, alias->target, args) : nullptr;
}

#endif // LLVM_AVX10_H
