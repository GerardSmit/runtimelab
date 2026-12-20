#pragma once

// NAOT-LLVM: an LLVM pass plugin that expands 64-bit shifts by a variable amount into 32-bit operations.
//
// LLVM's MIPS backend lowers these shifts on 32-bit targets through SHL_PARTS, SRL_PARTS and SRA_PARTS into
// 32-bit shifts by the whole amount, relying on the hardware to use only its low 5 bits. In the selection DAG they
// are generic shifts, which are undefined for amounts of 32 or more, so when a later combine learns that the amount
// is at least 32 it folds them to zero. The expansion of a 64-bit count of leading zeros gives it that knowledge:
// x << ctlz(x) becomes 0 when the upper half of x is known to be zero, which broke the shortest formatting of float.
// This pass masks the 32-bit shift amounts itself, after the optimizer has run, so no shift that reaches the backend
// can be out of range.
//
// TODO-LLVM: remove this plugin, the loading of it by the wrappers of the sysroot (build-o32-sysroot.sh) and its
// copy into the SDK (env.sh) once LLVM's MIPS backend masks the amounts itself. The bug is in
// MipsTargetLowering::lowerShiftLeftParts and lowerShiftRightParts: they build the 32-bit shifts from ISD::SHL and
// ISD::SRL nodes with the unmasked 64-bit amount, which is only defined below 32. No report of it was found in
// LLVM's issue tracker; the reports of the same functions (a masked amount, and the condition of the select) are
// about other defects. build-o32-sysroot.sh checks that the plugin is loaded. See issue #404.

#include "llvm/IR/IRBuilder.h"
#include "llvm/IR/InstIterator.h"
#include "llvm/IR/PassManager.h"
#include "llvm/Passes/PassBuilder.h"

using namespace llvm;

namespace {

Value* Expand(BinaryOperator& shift)
{
    IRBuilder<> b(&shift);
    Type* i32 = b.getInt32Ty();
    Type* i64 = b.getInt64Ty();

    Value* value = shift.getOperand(0);
    Value* lo = b.CreateTrunc(value, i32);
    Value* hi = b.CreateTrunc(b.CreateLShr(value, 32), i32);
    Value* amount = b.CreateTrunc(shift.getOperand(1), i32);
    Value* small = b.CreateAnd(amount, 31);
    Value* wide = b.CreateICmpNE(b.CreateAnd(amount, 32), b.getInt32(0));
    // 31 - small, so that the bits that cross halves move by two in-range shifts.
    Value* rest = b.CreateXor(small, 31);

    Value* resultLo;
    Value* resultHi;
    if (shift.getOpcode() == Instruction::Shl)
    {
        Value* shiftedLo = b.CreateShl(lo, small);
        Value* shiftedHi = b.CreateOr(b.CreateShl(hi, small), b.CreateLShr(b.CreateLShr(lo, 1), rest));
        resultLo = b.CreateSelect(wide, b.getInt32(0), shiftedLo);
        resultHi = b.CreateSelect(wide, shiftedLo, shiftedHi);
    }
    else
    {
        bool arithmetic = shift.getOpcode() == Instruction::AShr;
        Value* shiftedHi = arithmetic ? b.CreateAShr(hi, small) : b.CreateLShr(hi, small);
        Value* shiftedLo = b.CreateOr(b.CreateLShr(lo, small), b.CreateShl(b.CreateShl(hi, 1), rest));
        resultLo = b.CreateSelect(wide, shiftedHi, shiftedLo);
        resultHi = b.CreateSelect(wide, arithmetic ? b.CreateAShr(hi, 31) : b.getInt32(0), shiftedHi);
    }
    return b.CreateOr(b.CreateZExt(resultLo, i64), b.CreateShl(b.CreateZExt(resultHi, i64), 32));
}

struct ExpandI64Shifts : PassInfoMixin<ExpandI64Shifts>
{
    PreservedAnalyses run(Function& function, FunctionAnalysisManager&)
    {
        if (!function.getParent()->getTargetTriple().isMIPS32())
            return PreservedAnalyses::all();

        SmallVector<BinaryOperator*, 16> shifts;
        for (Instruction& instruction : instructions(function))
        {
            auto* shift = dyn_cast<BinaryOperator>(&instruction);
            if (shift != nullptr && shift->isShift() && shift->getType()->isIntegerTy(64) &&
                !isa<ConstantInt>(shift->getOperand(1)))
            {
                shifts.push_back(shift);
            }
        }

        for (BinaryOperator* shift : shifts)
        {
            shift->replaceAllUsesWith(Expand(*shift));
            shift->eraseFromParent();
        }
        return shifts.empty() ? PreservedAnalyses::all() : PreservedAnalyses::none();
    }

    // Run at -O0 and on optnone functions too: the backend miscompiles those as well.
    static bool isRequired() { return true; }
};

} // namespace
