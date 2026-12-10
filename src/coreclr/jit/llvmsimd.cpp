// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// ================================================================================================================
// |                                     SIMD and hardware intrinsics codegen                                     |
// ================================================================================================================
//
// SIMD values ("TYP_SIMD16", i. e. Vector128<T>) are represented as "<16 x i8>" LLVM values, which the operations
// below bitcast to "<N x T>" vectors of the node's base type as needed. With the "simd128" target feature, LLVM
// maps these to Wasm "v128" values and instructions.
//
// The importer only expands the intrinsics for which "IsHWIntrinsicSupported" returns "true"; the rest is left
// as calls to the managed implementations. The nodes handled here are the ones the importer, and the upstream
// Wasm support in "gtNewSimd*Node", create for those intrinsics.
//

#include "llvm.h"

void Llvm::setSimdAccessAlignment(Value* loadOrStore)
{
    // SIMD values are 16 byte aligned per the data layout, but managed code does not provide that
    // guarantee (neither for heap nor for shadow stack locations). Wasm itself has no alignment
    // requirements for "v128" accesses.
    if (llvm::LoadInst* load = llvm::dyn_cast<llvm::LoadInst>(loadOrStore))
    {
        if (load->getType()->isVectorTy())
        {
            load->setAlignment(llvm::Align(1));
        }
    }
    else if (llvm::StoreInst* store = llvm::dyn_cast<llvm::StoreInst>(loadOrStore))
    {
        if (store->getValueOperand()->getType()->isVectorTy())
        {
            store->setAlignment(llvm::Align(1));
        }
    }
}

#ifdef FEATURE_SIMD
void Llvm::buildCnsVec(GenTreeVecCon* node)
{
    assert(node->TypeIs(TYP_SIMD16));

    ArrayRef<uint8_t> bytes(node->gtSimdVal.u8, genTypeSize(node));
    mapGenTreeToValue(node, llvm::ConstantDataVector::get(m_context->Context, bytes));
}
#endif // FEATURE_SIMD

#ifdef FEATURE_HW_INTRINSICS
//------------------------------------------------------------------------
// IsHWIntrinsicSupported: Can the LLVM backend generate code for this intrinsic?
//
// Arguments:
//    intrinsic    - The intrinsic, as looked up by the importer
//    simdBaseType - Its base type
//
// Return Value:
//    Whether the importer should expand "intrinsic".
//
bool Llvm::IsHWIntrinsicSupported(NamedIntrinsic intrinsic, var_types simdBaseType) const
{
    switch (intrinsic)
    {
        // Reinterpretations, constants and element access.
        case NI_Vector_As:
        case NI_Vector_AsByte:
        case NI_Vector_AsDouble:
        case NI_Vector_AsInt16:
        case NI_Vector_AsInt32:
        case NI_Vector_AsInt64:
        case NI_Vector_AsNInt:
        case NI_Vector_AsNUInt:
        case NI_Vector_AsSByte:
        case NI_Vector_AsSingle:
        case NI_Vector_AsUInt16:
        case NI_Vector_AsUInt32:
        case NI_Vector_AsUInt64:
        case NI_Vector_get_Zero:
        case NI_Vector_get_AllBitsSet:
        case NI_Vector_get_One:
        case NI_Vector_Create:
        case NI_Vector_CreateScalar:
        case NI_Vector_CreateScalarUnsafe:
        case NI_Vector_GetElement:
        case NI_Vector_ToScalar:
        case NI_Vector_WithElement:
        case NI_Vector_LoadUnsafe:
        case NI_Vector_StoreUnsafe:
            return true;

        // Element-wise arithmetic and bitwise operations.
        case NI_Vector_op_Addition:
        case NI_Vector_op_Subtraction:
        case NI_Vector_op_UnaryNegation:
        case NI_Vector_op_UnaryPlus:
        case NI_Vector_op_BitwiseAnd:
        case NI_Vector_op_BitwiseOr:
        case NI_Vector_op_ExclusiveOr:
        case NI_Vector_op_OnesComplement:
        case NI_Vector_AndNot:
        case NI_Vector_ConditionalSelect:
            return true;

        case NI_Vector_op_Multiply:
            // Wasm has no byte multiplication; upstream imports it as a widening sequence we do not support yet.
            return !varTypeIsByte(simdBaseType);

        case NI_Vector_op_Division:
            return varTypeIsFloating(simdBaseType);

        // Comparisons.
        case NI_Vector_op_Equality:
        case NI_Vector_op_Inequality:
        case NI_Vector_Equals:
        case NI_Vector_EqualsAny:
        case NI_Vector_GreaterThan:
        case NI_Vector_GreaterThanAll:
        case NI_Vector_GreaterThanAny:
        case NI_Vector_GreaterThanOrEqual:
        case NI_Vector_GreaterThanOrEqualAll:
        case NI_Vector_GreaterThanOrEqualAny:
        case NI_Vector_LessThan:
        case NI_Vector_LessThanAll:
        case NI_Vector_LessThanAny:
        case NI_Vector_LessThanOrEqual:
        case NI_Vector_LessThanOrEqualAll:
        case NI_Vector_LessThanOrEqualAny:
            return true;

        // TODO-LLVM: the rest of the Vector128 API surface (Min/Max, Abs, shifts, Sum, Shuffle, Narrow/Widen,
        // conversions, ExtractMostSignificantBits, ...), System.Numerics vectors and PackedSimd.
        default:
            return false;
    }
}

llvm::FixedVectorType* Llvm::getLlvmVectorType(var_types simdBaseType)
{
    assert(varTypeIsArithmetic(simdBaseType));
    Type* elementType = getLlvmTypeForVarType(simdBaseType);
    return llvm::FixedVectorType::get(elementType, 16 / genTypeSize(simdBaseType));
}

Value* Llvm::consumeSimdOperand(GenTree* operand, var_types simdBaseType)
{
    assert(operand->TypeIs(TYP_SIMD16));
    Value* value = consumeValue(operand, getLlvmTypeForVarType(TYP_SIMD16));
    return _builder.CreateBitCast(value, getLlvmVectorType(simdBaseType));
}

// Consume a scalar operand (an element value) as the element type of "simdBaseType" vectors.
Value* Llvm::consumeSimdScalarOperand(GenTree* operand, var_types simdBaseType)
{
    Type* elementType = getLlvmTypeForVarType(simdBaseType);
    if (varTypeIsFloating(simdBaseType))
    {
        assert(operand->TypeIs(simdBaseType));
        return consumeValue(operand, elementType);
    }

    Value* value = consumeValue(operand, getLlvmTypeForVarType(genActualType(operand)));
    return _builder.CreateZExtOrTrunc(value, elementType);
}

// Returns the "<N x i1>" result of comparing two "<N x T>" vectors.
Value* Llvm::buildSimdCompare(NamedIntrinsic id, var_types simdBaseType, Value* op1Value, Value* op2Value)
{
    bool isFloating = varTypeIsFloating(simdBaseType);
    bool isUnsigned = varTypeIsUnsigned(simdBaseType);
    llvm::CmpInst::Predicate predicate;
    switch (id)
    {
        case NI_PackedSimd_CompareEqual:
        case NI_Vector_op_Equality:
            predicate = isFloating ? llvm::CmpInst::FCMP_OEQ : llvm::CmpInst::ICMP_EQ;
            break;
        case NI_PackedSimd_CompareNotEqual:
        case NI_Vector_op_Inequality:
            predicate = isFloating ? llvm::CmpInst::FCMP_UNE : llvm::CmpInst::ICMP_NE;
            break;
        case NI_PackedSimd_CompareLessThan:
            predicate = isFloating ? llvm::CmpInst::FCMP_OLT : (isUnsigned ? llvm::CmpInst::ICMP_ULT : llvm::CmpInst::ICMP_SLT);
            break;
        case NI_PackedSimd_CompareLessThanOrEqual:
            predicate = isFloating ? llvm::CmpInst::FCMP_OLE : (isUnsigned ? llvm::CmpInst::ICMP_ULE : llvm::CmpInst::ICMP_SLE);
            break;
        case NI_PackedSimd_CompareGreaterThan:
            predicate = isFloating ? llvm::CmpInst::FCMP_OGT : (isUnsigned ? llvm::CmpInst::ICMP_UGT : llvm::CmpInst::ICMP_SGT);
            break;
        case NI_PackedSimd_CompareGreaterThanOrEqual:
            predicate = isFloating ? llvm::CmpInst::FCMP_OGE : (isUnsigned ? llvm::CmpInst::ICMP_UGE : llvm::CmpInst::ICMP_SGE);
            break;
        default:
            unreached();
    }

    return isFloating ? _builder.CreateFCmp(predicate, op1Value, op2Value)
                      : _builder.CreateICmp(predicate, op1Value, op2Value);
}

// Returns the "i1" result of and-ing ("any": or-ing) all lanes of a "<N x i1>" mask.
Value* Llvm::buildSimdAllLanes(Value* maskValue, bool any)
{
    return any ? _builder.CreateOrReduce(maskValue) : _builder.CreateAndReduce(maskValue);
}

void Llvm::buildHWIntrinsic(GenTreeHWIntrinsic* node)
{
    NamedIntrinsic id = node->GetHWIntrinsicId();
    var_types simdBaseType = node->GetSimdBaseType();
    unsigned operandCount = static_cast<unsigned>(node->GetOperandCount());
    assert(node->GetSimdSize() == 16);
    assert(varTypeIsArithmetic(simdBaseType));

    bool isFloating = varTypeIsFloating(simdBaseType);
    bool isUnsigned = varTypeIsUnsigned(simdBaseType);
    llvm::FixedVectorType* vectorType = getLlvmVectorType(simdBaseType);
    llvm::VectorType* intVectorType = llvm::VectorType::getInteger(vectorType);
    unsigned elementCount = vectorType->getNumElements();
    Type* simdLlvmType = getLlvmTypeForVarType(TYP_SIMD16);

    auto simdOp = [&](unsigned index) {
        return consumeSimdOperand(node->Op(index), simdBaseType);
    };
    auto intSimdOp = [&](unsigned index) {
        return _builder.CreateBitCast(consumeSimdOperand(node->Op(index), simdBaseType), intVectorType);
    };
    auto indexOp = [&](unsigned index) {
        return consumeValue(node->Op(index), Type::getInt32Ty(m_context->Context));
    };
    auto maskToVector = [&](Value* mask) {
        return _builder.CreateSExt(mask, intVectorType);
    };

    Value* result = nullptr;
    switch (id)
    {
        // Creation and element access.
        case NI_Vector_Create:
        case NI_PackedSimd_Splat:
            if (operandCount == 1)
            {
                result = _builder.CreateVectorSplat(elementCount, consumeSimdScalarOperand(node->Op(1), simdBaseType));
            }
            else
            {
                assert(operandCount == elementCount);
                result = llvm::PoisonValue::get(vectorType);
                for (unsigned i = 0; i < elementCount; i++)
                {
                    Value* elementValue = consumeSimdScalarOperand(node->Op(i + 1), simdBaseType);
                    result = _builder.CreateInsertElement(result, elementValue, _builder.getInt32(i));
                }
            }
            break;

        case NI_Vector_CreateScalar:
        case NI_Vector_CreateScalarUnsafe: // We do not take advantage of the upper elements being undefined.
            result = _builder.CreateInsertElement(llvm::Constant::getNullValue(vectorType),
                                                  consumeSimdScalarOperand(node->Op(1), simdBaseType),
                                                  _builder.getInt32(0));
            break;

        case NI_Vector_GetElement:
        case NI_PackedSimd_ExtractScalar:
        case NI_Vector_ToScalar:
        {
            Value* vectorValue = simdOp(1);
            Value* indexValue = (id == NI_Vector_ToScalar) ? _builder.getInt32(0) : indexOp(2);
            result = _builder.CreateExtractElement(vectorValue, indexValue);
            break;
        }

        case NI_Vector_WithElement:
        case NI_PackedSimd_ReplaceScalar:
        {
            Value* vectorValue = simdOp(1);
            Value* indexValue = indexOp(2);
            Value* elementValue = consumeSimdScalarOperand(node->Op(3), simdBaseType);
            result = _builder.CreateInsertElement(vectorValue, elementValue, indexValue);
            break;
        }

        // Arithmetic.
        case NI_PackedSimd_Add:
            result = isFloating ? _builder.CreateFAdd(simdOp(1), simdOp(2)) : _builder.CreateAdd(simdOp(1), simdOp(2));
            break;
        case NI_PackedSimd_Subtract:
            result = isFloating ? _builder.CreateFSub(simdOp(1), simdOp(2)) : _builder.CreateSub(simdOp(1), simdOp(2));
            break;
        case NI_PackedSimd_Multiply:
            result = isFloating ? _builder.CreateFMul(simdOp(1), simdOp(2)) : _builder.CreateMul(simdOp(1), simdOp(2));
            break;
        case NI_PackedSimd_Divide:
            assert(isFloating);
            result = _builder.CreateFDiv(simdOp(1), simdOp(2));
            break;
        case NI_PackedSimd_Negate:
            result = isFloating ? _builder.CreateFNeg(simdOp(1)) : _builder.CreateNeg(simdOp(1));
            break;

        // Bitwise operations; these are done on integer vectors since LLVM does not allow them on FP ones.
        case NI_PackedSimd_And:
            result = _builder.CreateAnd(intSimdOp(1), intSimdOp(2));
            break;
        case NI_PackedSimd_Or:
            result = _builder.CreateOr(intSimdOp(1), intSimdOp(2));
            break;
        case NI_PackedSimd_Xor:
            result = _builder.CreateXor(intSimdOp(1), intSimdOp(2));
            break;
        case NI_PackedSimd_Not:
            result = _builder.CreateNot(intSimdOp(1));
            break;
        case NI_PackedSimd_AndNot: // op1 & ~op2, like "v128.andnot".
        {
            Value* op1Value = intSimdOp(1);
            result = _builder.CreateAnd(op1Value, _builder.CreateNot(intSimdOp(2)));
            break;
        }
        case NI_Vector_ConditionalSelect: // (op2 & op1) | (op3 & ~op1).
        case NI_PackedSimd_BitwiseSelect: // (op1 & op3) | (op2 & ~op3), like "v128.bitselect".
        {
            Value* maskValue;
            Value* trueValue;
            Value* falseValue;
            if (id == NI_Vector_ConditionalSelect)
            {
                maskValue = intSimdOp(1);
                trueValue = intSimdOp(2);
                falseValue = intSimdOp(3);
            }
            else
            {
                trueValue = intSimdOp(1);
                falseValue = intSimdOp(2);
                maskValue = intSimdOp(3);
            }
            result = _builder.CreateOr(_builder.CreateAnd(trueValue, maskValue),
                                       _builder.CreateAnd(falseValue, _builder.CreateNot(maskValue)));
            break;
        }

        // Comparisons, producing all-bits-set or zero elements.
        case NI_PackedSimd_CompareEqual:
        case NI_PackedSimd_CompareNotEqual:
        case NI_PackedSimd_CompareLessThan:
        case NI_PackedSimd_CompareLessThanOrEqual:
        case NI_PackedSimd_CompareGreaterThan:
        case NI_PackedSimd_CompareGreaterThanOrEqual:
            result = maskToVector(buildSimdCompare(id, simdBaseType, simdOp(1), simdOp(2)));
            break;

        // Whole-vector comparisons, producing a bool.
        case NI_Vector_op_Equality:
            result = buildSimdAllLanes(buildSimdCompare(id, simdBaseType, simdOp(1), simdOp(2)), /* any */ false);
            break;
        case NI_Vector_op_Inequality:
            result = buildSimdAllLanes(buildSimdCompare(id, simdBaseType, simdOp(1), simdOp(2)), /* any */ true);
            break;
        case NI_PackedSimd_AllTrue: // All elements are non-zero.
            result = buildSimdAllLanes(_builder.CreateIsNotNull(intSimdOp(1)), /* any */ false);
            break;
        case NI_PackedSimd_AnyTrue: // Any bit is set.
            result = buildSimdAllLanes(_builder.CreateIsNotNull(intSimdOp(1)), /* any */ true);
            break;

        default:
            // The importer should only create the nodes we support - see "IsHWIntrinsicSupported".
            JITDUMP("Unsupported hardware intrinsic: %s\n", HWIntrinsicInfo::lookupName(id));
            NYI("LLVM/HWIntrinsic");
    }

    // Normalize the result to the type of the node.
    if (node->TypeIs(TYP_SIMD16))
    {
        result = _builder.CreateBitCast(result, simdLlvmType);
    }
    else
    {
        Type* nodeLlvmType = getLlvmTypeForVarType(node->TypeGet());
        if (result->getType() != nodeLlvmType)
        {
            // Small elements extracted as "int", or bools produced as "i1".
            assert(result->getType()->isIntegerTy() && nodeLlvmType->isIntegerTy());
            bool isSigned = !result->getType()->isIntegerTy(1) && !isUnsigned;
            result = _builder.CreateIntCast(result, nodeLlvmType, isSigned);
        }
    }

    mapGenTreeToValue(node, result);
}
#endif // FEATURE_HW_INTRINSICS
