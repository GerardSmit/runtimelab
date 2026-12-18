// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef LLVMX86EXTENSIONS_H
#define LLVMX86EXTENSIONS_H

#include "llvmtargetfeatures.h"
#include "llvm/ADT/StringSwitch.h"
#include "llvm/IR/IRBuilder.h"
#include "llvm/IR/IntrinsicsX86.h"

namespace llvmx86extensions
{
using namespace llvm;

struct WidthIntrinsics
{
    Intrinsic::ID v128, v256, v512;

    Intrinsic::ID get(unsigned width) const
    {
        assert(width == 128 || width == 256 || width == 512);
        return width == 128 ? v128 : width == 256 ? v256 : v512;
    }
};

static SmallVector<Value*, 3> loadOperands(IRBuilder<>& builder, Intrinsic::ID id, ArrayRef<Value*> storage)
{
    FunctionType* type = Intrinsic::getType(builder.getContext(), id);
    assert(type->getNumParams() + 1 == storage.size());
    SmallVector<Value*, 3> operands;
    for (unsigned index = 0; index < type->getNumParams(); index++)
    {
        operands.push_back(builder.CreateAlignedLoad(type->getParamType(index), storage[index + 1], Align(1)));
    }
    return operands;
}

static Value* lowerAes(IRBuilder<>& builder, StringRef method, ArrayRef<Value*> storage)
{
    Intrinsic::ID id = StringSwitch<Intrinsic::ID>(method)
                           .Case("Encrypt", Intrinsic::x86_aesni_aesenc)
                           .Case("EncryptLast", Intrinsic::x86_aesni_aesenclast)
                           .Case("Decrypt", Intrinsic::x86_aesni_aesdec)
                           .Case("DecryptLast", Intrinsic::x86_aesni_aesdeclast)
                           .Case("InverseMixColumns", Intrinsic::x86_aesni_aesimc)
                           .Case("KeygenAssist", Intrinsic::x86_aesni_aeskeygenassist)
                           .Default(Intrinsic::not_intrinsic);
    if (id == Intrinsic::not_intrinsic)
    {
        return nullptr;
    }

    auto operands = loadOperands(builder, id, storage);
    if (id != Intrinsic::x86_aesni_aeskeygenassist)
    {
        return builder.CreateIntrinsic(id, ArrayRef<Type*>(), operands);
    }

    // AESKEYGENASSIST takes an immediate and XORs it into bytes 4 and 12.
    // Compute the other bytes with immediate zero and apply the control in IR.
    Value* mask   = builder.CreateShl(builder.CreateZExt(operands[1], builder.getInt64Ty()), 32);
    Value* result = builder.CreateIntrinsic(id, ArrayRef<Type*>(), {operands[0], builder.getInt8(0)});
    return builder.CreateXor(result, builder.CreateVectorSplat(2, mask));
}

static Value* lowerPclmulqdq(IRBuilder<>& builder, unsigned width, ArrayRef<Value*> storage)
{
    Intrinsic::ID id =
        WidthIntrinsics{Intrinsic::x86_pclmulqdq, Intrinsic::x86_pclmulqdq_256, Intrinsic::x86_pclmulqdq_512}.get(
            width);
    auto operands = loadOperands(builder, id, storage);

    // Each control bit selects the low or high 64-bit half of every 128-bit lane.
    // Move the chosen halves to the low positions so a fixed immediate can be used.
    SmallVector<int, 8> swapMask;
    for (unsigned index = 0; index < width / 64; index++)
    {
        swapMask.push_back(index ^ 1);
    }
    for (unsigned index = 0; index < 2; index++)
    {
        Value* high     = builder.CreateICmpNE(builder.CreateAnd(operands[2], 1 << (index * 4)), builder.getInt8(0));
        Value* swapped  = builder.CreateShuffleVector(operands[index], swapMask);
        operands[index] = builder.CreateSelect(high, swapped, operands[index]);
    }
    operands[2] = builder.getInt8(0);
    return builder.CreateIntrinsic(id, ArrayRef<Type*>(), operands);
}

static Value* lowerGfni(IRBuilder<>& builder, StringRef method, unsigned width, ArrayRef<Value*> storage)
{
    const WidthIntrinsics ids =
        StringSwitch<WidthIntrinsics>(method)
            .Case("GaloisFieldMultiply",
                  {Intrinsic::x86_vgf2p8mulb_128, Intrinsic::x86_vgf2p8mulb_256, Intrinsic::x86_vgf2p8mulb_512})
            .Case("GaloisFieldAffineTransform", {Intrinsic::x86_vgf2p8affineqb_128, Intrinsic::x86_vgf2p8affineqb_256,
                                                 Intrinsic::x86_vgf2p8affineqb_512})
            .Case("GaloisFieldAffineTransformInverse",
                  {Intrinsic::x86_vgf2p8affineinvqb_128, Intrinsic::x86_vgf2p8affineinvqb_256,
                   Intrinsic::x86_vgf2p8affineinvqb_512})
            .Default({});
    Intrinsic::ID id = ids.get(width);
    if (id == Intrinsic::not_intrinsic)
    {
        return nullptr;
    }

    auto operands = loadOperands(builder, id, storage);
    if (operands.size() == 2)
    {
        return builder.CreateIntrinsic(id, ArrayRef<Type*>(), operands);
    }

    // The affine constant is XORed into each result byte after the matrix multiplication.
    Value* result = builder.CreateIntrinsic(id, ArrayRef<Type*>(), {operands[0], operands[1], builder.getInt8(0)});
    return builder.CreateXor(result, builder.CreateVectorSplat(width / 8, operands[2]));
}

} // namespace llvmx86extensions

static llvm::Value* lowerX86Extension(llvm::IRBuilder<>&           builder,
                                      llvm::StringRef              op,
                                      llvm::ArrayRef<llvm::Value*> storage)
{
    using namespace llvm;
    using namespace llvmx86extensions;
    auto [family, rest] = op.split('_');
    if (!rest.consume_front("V256_"))
    {
        rest.consume_front("V512_");
    }
    auto [method, types] = rest.split('_');
    unsigned width       = types.starts_with("V512") ? 512 : types.starts_with("V256") ? 256 : 128;
    Value*   result      = nullptr;
    Function* function = builder.GetInsertBlock()->getParent();
    if (family == "Aes")
    {
        addTargetFeatures(function, "+aes");
        result = lowerAes(builder, method, storage);
    }
    else if (family == "Pclmulqdq" && method == "CarrylessMultiply")
    {
        addTargetFeatures(function, width == 128 ? "+pclmul" : width == 256 ? "+vpclmulqdq,+avx" : "+vpclmulqdq,+avx512f,+avx512bw");
        result = lowerPclmulqdq(builder, width, storage);
    }
    else if (family == "Gfni")
    {
        addTargetFeatures(function, width == 128 ? "+gfni" : width == 256 ? "+gfni,+avx" : "+gfni,+avx512f,+avx512bw");
        result = lowerGfni(builder, method, width, storage);
    }
    return result != nullptr ? builder.CreateAlignedStore(result, storage[0], Align(1)) : nullptr;
}

#endif // LLVMX86EXTENSIONS_H
