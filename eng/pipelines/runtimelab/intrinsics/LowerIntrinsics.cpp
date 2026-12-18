// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "llvm/IR/InlineAsm.h"
#include "llvm/IR/Module.h"
#include "llvm/IR/Verifier.h"
#include "llvm/TargetParser/Triple.h"
#include "llvmavx2.h"
#include "llvmavx512.h"
#include "llvmavx512bmm.h"
#include "llvmfma.h"
#include "llvmbmi.h"
#include "llvmsse.h"

#include <iostream>
#include <string>

int main()
{
    using namespace llvm;

    LLVMContext context;
    IRBuilder<> builder(context);
    Module module("intrinsics", context);
    module.setTargetTriple(Triple("x86_64-pc-linux-gnu"));

    std::string name;
    unsigned arity;
    unsigned resultBytes;
    unsigned signatures = 0;
    while (std::cin >> name >> arity >> resultBytes)
    {
        SmallVector<Type*, 6> parameters(arity + 1, builder.getPtrTy());
        auto* signature = FunctionType::get(builder.getVoidTy(), parameters, false);
        auto* function = Function::Create(signature, GlobalValue::ExternalLinkage, name, module);
        builder.SetInsertPoint(BasicBlock::Create(context, "entry", function));

        SmallVector<Value*, 6> storage;
        for (Argument& parameter : function->args())
        {
            storage.push_back(&parameter);
        }
        if (resultBytes == 0)
        {
            storage[0] = ConstantPointerNull::get(builder.getPtrTy());
        }

        StringRef operation(name);
        Value* result;
        if (operation.consume_front("Bmi1_") || operation.consume_front("Bmi2_"))
        {
            result = lowerBmi(builder, operation, storage);
        }
        else if (operation.consume_front("Avx512Bmm_"))
        {
            result = lowerAvx512Bmm(builder, operation, storage);
        }
        else if (operation.starts_with("Avx512"))
        {
            function->addFnAttr("target-features", "+avx512f,+avx512bw,+avx512cd,+avx512vl,+avx512dq,+avx512vbmi,+avx512vbmi2");
            result = lowerAvx512(builder, operation, storage);
        }
        else if (operation.starts_with("Fma_"))
        {
            function->addFnAttr("target-features", "+avx,+avx2,+fma");
            result = lowerFma(builder, operation, storage);
        }
        else if (operation.starts_with("Avx2_"))
        {
            function->addFnAttr("target-features", "+avx,+avx2");
            result = lowerAvx2(builder, operation, storage);
        }
        else if (operation.starts_with("Avx_"))
        {
            function->addFnAttr("target-features", "+avx,-avx2");
            result = lowerAvx(builder, operation, storage);
        }
        else
        {
            auto features = StringSwitch<StringRef>(operation.split('_').first)
                                .Case("Sse3", "+sse3")
                                .Case("Ssse3", "+ssse3")
                                .Case("Sse41", "+sse4.1")
                                .Default("+sse2");
            function->addFnAttr("target-features", features);
            result = lowerSse(builder, operation, storage);
        }

        if (result == nullptr)
        {
            errs() << "Missing lowering for " << name << '\n';
            return 1;
        }
        if (resultBytes != 0)
        {
            auto* store = dyn_cast<StoreInst>(result);
            if (store == nullptr || store->getPointerOperand() != storage[0] ||
                store->getValueOperand()->getType()->getPrimitiveSizeInBits() != resultBytes * 8)
            {
                errs() << "Invalid result store for " << name << '\n';
                return 1;
            }
        }
        builder.CreateRetVoid();
        if (verifyFunction(*function, &errs()))
        {
            errs() << "Invalid LLVM IR for " << name << '\n';
            return 1;
        }
        signatures++;
    }

    if (!std::cin.eof() || signatures == 0 || verifyModule(module, &errs()))
    {
        errs() << "Invalid signature list or LLVM module\n";
        return 1;
    }
    errs() << "Verified " << signatures << " intrinsic signatures\n";
    module.print(outs(), nullptr);
    return 0;
}
