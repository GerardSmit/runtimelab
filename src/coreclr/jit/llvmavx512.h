// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef LLVM_AVX512_H
#define LLVM_AVX512_H

#include "llvmrecipes.h"

namespace
{
#include "llvmavx512recipes.inl"
}

static llvm::Value* lowerAvx512(llvm::IRBuilder<>& builder, llvm::StringRef op, llvm::ArrayRef<llvm::Value*> args)
{
    auto* entry = findIntrinsicRecipe(Avx512Entries, op);
    if (entry == nullptr)
        return nullptr;

    unsigned start = Avx512Offsets[entry->recipe];
    unsigned end = Avx512Offsets[entry->recipe + 1];
    if (end == start + 1)
        return emitIntrinsicRecipe(builder, Avx512Fragments[start], args);

    std::string ir;
    for (unsigned i = start; i < end; i++)
        ir += Avx512Fragments[i];
    return emitIntrinsicRecipe(builder, ir, args);
}

#endif // LLVM_AVX512_H
