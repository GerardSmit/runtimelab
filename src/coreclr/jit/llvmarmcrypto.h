// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#ifndef LLVM_ARM_CRYPTO_H
#define LLVM_ARM_CRYPTO_H

#include "llvm/ADT/StringSwitch.h"
#include "llvm/IR/IRBuilder.h"
#include "llvm/IR/IntrinsicsAArch64.h"

#include <iterator>

namespace
{
using namespace llvm;

class ArmCryptoLowering
{
    IRBuilder<>&              m_builder;
    ArrayRef<Value*>          m_storage;
    SmallVector<StringRef, 4> m_types;

    Value* load(Type* type, unsigned index, unsigned lane = 0)
    {
        // The managed vector is passed by address, so load just the element
        // consumed by the operation.
        Value* ptr = m_storage[index + 1];
        if (lane != 0)
        {
            ptr = m_builder.CreateConstGEP1_32(type, ptr, lane);
        }
        return m_builder.CreateAlignedLoad(type, ptr, Align(1));
    }

    Value* call(Intrinsic::ID id, Type* type)
    {
        if (id == Intrinsic::not_intrinsic)
        {
            return nullptr;
        }
        SmallVector<Value*, 4> values;
        for (unsigned index = 0; index < m_types.size(); index++)
        {
            values.push_back(load(type, index));
        }
        return m_builder.CreateIntrinsic(id, values);
    }

    FixedVectorType* vector(Type* elementType, StringRef type)
    {
        unsigned width = type.starts_with("V128") ? 128 : 64;
        return FixedVectorType::get(elementType, width / elementType->getIntegerBitWidth());
    }

    Value* aes(StringRef name)
    {
        Type* bytes = FixedVectorType::get(m_builder.getInt8Ty(), 16);
        if (name == "PolynomialMultiplyWideningLower" || name == "PolynomialMultiplyWideningUpper")
        {
            unsigned lane = name.ends_with("Upper") ? 1 : 0;
            Type* type = m_builder.getInt64Ty();
            return m_builder.CreateIntrinsic(Intrinsic::aarch64_neon_pmull64,
                                             {load(type, 0, lane), load(type, 1, lane)});
        }

        Intrinsic::ID id = StringSwitch<Intrinsic::ID>(name)
            .Case("Encrypt", Intrinsic::aarch64_crypto_aese)
            .Case("Decrypt", Intrinsic::aarch64_crypto_aesd)
            .Case("MixColumns", Intrinsic::aarch64_crypto_aesmc)
            .Case("InverseMixColumns", Intrinsic::aarch64_crypto_aesimc)
            .Default(Intrinsic::not_intrinsic);
        return call(id, bytes);
    }

public:
    ArmCryptoLowering(IRBuilder<>& builder, ArrayRef<Value*> storage) : m_builder(builder), m_storage(storage)
    {
    }

    Value* lower(StringRef operation)
    {
        auto [family, rest] = operation.split('_');
        rest.consume_front("Arm64_");
        auto [name, types] = rest.split('_');
        types.split(m_types, '_', -1, false);
        if (m_types.empty() || m_types.size() + 1 != m_storage.size())
        {
            return nullptr;
        }

        using Lower = Value* (ArmCryptoLowering::*)(StringRef);
        Lower lowerFamily = StringSwitch<Lower>(family)
            .Case("Aes", &ArmCryptoLowering::aes)
            .Default(nullptr);
        Value* value = lowerFamily == nullptr ? nullptr : (this->*lowerFamily)(name);
        return value == nullptr ? nullptr : m_builder.CreateAlignedStore(value, m_storage[0], Align(1));
    }
};
}

static llvm::Value* lowerArmCrypto(llvm::IRBuilder<>& builder, llvm::StringRef operation, llvm::ArrayRef<llvm::Value*> storage)
{
    return ArmCryptoLowering(builder, storage).lower(operation);
}

#endif // LLVM_ARM_CRYPTO_H
