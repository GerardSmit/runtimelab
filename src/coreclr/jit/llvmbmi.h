// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef _LLVM_BMI_H_
#define _LLVM_BMI_H_

// Optional x86 extensions must stay inside the managed feature guard.
// Setting target-features on the enclosing function would also enable them
// on paths that run before the guard.
static llvm::Value* lowerBmi(llvm::IRBuilder<>& builder, llvm::StringRef op, llvm::ArrayRef<llvm::Value*> args)
{
    using namespace llvm;
    bool wide = op.consume_front("X64_");
    IntegerType* type = wide ? builder.getInt64Ty() : builder.getInt32Ty();
    auto load = [&](unsigned index, Type* ty) {
        return builder.CreateAlignedLoad(ty, args[index], Align(1));
    };
    Value* value = load(1, type);
    Value* result;
    if (op.starts_with("AndNot_"))
        result = builder.CreateAnd(builder.CreateNot(value), load(2, type));
    else if (op.starts_with("ExtractLowestSetBit_"))
        result = builder.CreateAnd(value, builder.CreateNeg(value));
    else if (op.starts_with("GetMaskUpToLowestSetBit_"))
        result = builder.CreateXor(value, builder.CreateSub(value, ConstantInt::get(type, 1)));
    else if (op.starts_with("ResetLowestSetBit_"))
        result = builder.CreateAnd(value, builder.CreateSub(value, ConstantInt::get(type, 1)));
    else if (op.starts_with("TrailingZeroCount_"))
        result = builder.CreateBinaryIntrinsic(Intrinsic::cttz, value, builder.getFalse());
    else if (op.starts_with("BitFieldExtract_"))
    {
        Value* control;
        if (args.size() == 4)
        {
            Value* start = builder.CreateZExt(load(2, builder.getInt8Ty()), type);
            Value* length = builder.CreateZExt(load(3, builder.getInt8Ty()), type);
            control = builder.CreateOr(start, builder.CreateShl(length, 8));
        }
        else
            control = builder.CreateZExt(load(2, builder.getInt16Ty()), type);

        FunctionType* signature = FunctionType::get(type, {type, type}, false);
        InlineAsm* bextr = InlineAsm::get(signature, "bextr $2, $1, $0", "=r,r,r,~{flags}", false);
        result = builder.CreateCall(bextr, {value, control});
    }
    else if (op.starts_with("MultiplyNoFlags_"))
    {
        // The managed API returns the high half and optionally writes the low half.
        Type* productType = builder.getIntNTy(type->getBitWidth() * 2);
        Value* product = builder.CreateMul(builder.CreateZExt(value, productType),
                                           builder.CreateZExt(load(2, type), productType));
        if (args.size() == 4)
            builder.CreateAlignedStore(builder.CreateTrunc(product, type), load(3, builder.getPtrTy()), Align(1));
        result = builder.CreateTrunc(builder.CreateLShr(product, type->getBitWidth()), type);
    }
    else
    {
        const char* instruction;
        if (op.starts_with("ZeroHighBits_"))
            instruction = "bzhi $2, $1, $0";
        else if (op.starts_with("ParallelBitDeposit_"))
            instruction = "pdep $2, $1, $0";
        else if (op.starts_with("ParallelBitExtract_"))
            instruction = "pext $2, $1, $0";
        else
            return nullptr;

        FunctionType* signature = FunctionType::get(type, {type, type}, false);
        InlineAsm* operation = InlineAsm::get(signature, instruction, "=r,r,r,~{flags}", false);
        result = builder.CreateCall(operation, {value, load(2, type)});
    }

    return builder.CreateAlignedStore(result, args[0], Align(1));
}

#endif
