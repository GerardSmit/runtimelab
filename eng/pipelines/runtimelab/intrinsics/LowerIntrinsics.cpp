// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "llvm/IR/InlineAsm.h"
#include "llvm/IR/Module.h"
#include "llvm/IR/Verifier.h"
#include "llvm/TargetParser/Triple.h"
#include "llvmavx2.h"
#include "llvmavx10.h"
#include "llvmx86extensions.h"
#include "llvmavx512.h"
#include "llvmavx512bmm.h"
#include "llvmfma.h"
#include "llvmbmi.h"
#include "llvmsse.h"
#include "llvmsve.h"
#include "llvmadvsimd.h"
#include "llvmarmcrypto.h"

#include <iostream>
#include <string>

int main(int argc, char** argv)
{
    using namespace llvm;

    LLVMContext context;
    IRBuilder<> builder(context);
    Module module("intrinsics", context);
    bool arm64 = argc == 2 && StringRef(argv[1]) == "--arm64";
    module.setTargetTriple(Triple(arm64 ? "aarch64-linux-gnu" : "x86_64-pc-linux-gnu"));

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
        if (!arm64 && resultBytes == 0)
        {
            storage[0] = ConstantPointerNull::get(builder.getPtrTy());
        }

        StringRef operation(name);
        Value* result;
        if (arm64 && operation.starts_with("Sve"))
        {
            function->addFnAttr("target-features", "+sve2,+sve2-sha3,+sve2-sm4");
            result = lowerSve(builder, operation, storage);
        }
        else if (arm64)
        {
            function->addFnAttr("target-features", "+neon,+aes,+crc,+sha2,+sha3,+sm4,+rdm,+dotprod,+fullfp16");
            result = operation.starts_with("AdvSimd_") ? lowerAdvSimd(builder, operation, storage)
                                                      : lowerArmCrypto(builder, operation, storage);
        }
        else if (operation.starts_with("Bmi1_") || operation.starts_with("Bmi2_"))
        {
            result = lowerBmi(builder, operation, storage);
        }
        else if (operation.starts_with("Avx10"))
        {
            function->addFnAttr("target-features", operation.starts_with("Avx10v1_") ? "+avx10.1" : "+avx10.2");
            result = lowerAvx10(builder, operation, storage);
        }
        else if (operation.starts_with("Gfni_") || operation.starts_with("AvxVnni") ||
                 operation.starts_with("Aes_") || operation.starts_with("Pclmulqdq_"))
        {
            result = lowerX86Extension(builder, operation, storage);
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
