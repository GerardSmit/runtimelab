// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "jitpch.h"
#ifdef _MSC_VER
#pragma hdrstop
#endif

#include "llvminlinepolicy.h"

// LocalStructInlinePolicy adds rules for calls in loops to one of the policies of the JIT, mostly for local structs.
//
// A call that takes the address of a local struct, as "this", "ref" or "in", keeps the struct in memory for the whole
// method: neither the JIT nor LLVM can promote it to registers. In a loop, that costs much more than the call. Typical
// callees are the methods of struct enumerators, builders and math types. The base policies refuse many of them because
// of their size: DefaultPolicy allows 5 basic blocks and 100 bytes of IL, ExtendedDefaultPolicy 7 and 128. The rule
// inlines up to the limits below.
//
// A call that returns a struct through a buffer does the same to the struct that it returns. The methods which are then
// called on that struct, often within the callee, only get to the rule above once this call is inlined into the loop. It
// is always profitable within the limits of the base policy.
//
// DefaultPolicy also counts the blocks that go away because an argument is constant. Append("abc") of a StringBuilder has
// 9 blocks, but only 3 of them are left if the length is known, and the copy becomes two stores.
//
template <typename TBase>
class LocalStructInlinePolicy : public TBase
{
public:
    LocalStructInlinePolicy(Compiler* compiler, bool isPrejitRoot)
        : TBase(compiler, isPrejitRoot)
        , m_TakesLocalStructInLoop(false)
        , m_ReturnsStructInLoop(false)
        , m_IsAboveBaseLimit(false)
    {
    }

    void NoteBool(InlineObservation obs, bool value) override
    {
        if (obs == InlineObservation::CALLSITE_LOCAL_STRUCT_IN_LOOP)
        {
            m_TakesLocalStructInLoop = value;
            return;
        }
        if (obs == InlineObservation::CALLSITE_STRUCT_RETURN_IN_LOOP)
        {
            m_ReturnsStructInLoop = value;
            return;
        }
        TBase::NoteBool(obs, value);
    }

    void NoteInt(InlineObservation obs, int value) override
    {
        const unsigned count = static_cast<unsigned>(value);
        if (obs == InlineObservation::CALLEE_IL_CODE_SIZE)
        {
            m_IsAboveBaseLimit = !this->m_IsForceInline && !this->m_InsideThrowBlock && (count > GetBaseMaxILSize()) &&
                                 (count <= MAX_IL_SIZE_IN_LOOP);
            if (m_IsAboveBaseLimit)
            {
                // The arguments of the call are not known yet. See "DetermineProfitability".
                this->m_CodeSize = count;
                this->SetCandidate(InlineObservation::CALLEE_IS_DISCRETIONARY_INLINE);
                return;
            }
        }
        else if ((obs == InlineObservation::CALLEE_NUMBER_OF_BASIC_BLOCKS) && (count > 1) &&
                 ((m_TakesLocalStructInLoop && (count <= MAX_BASIC_BLOCKS_IN_LOOP)) ||
                  (FoldsTestsInLoop() && (count <= MAX_BASIC_BLOCKS_WITHOUT_TESTS + this->m_ConstantArgFeedsConstantTest))))
        {
            return;
        }
        TBase::NoteInt(obs, value);
    }

    void DetermineProfitability(CORINFO_METHOD_INFO* methodInfo) override
    {
        if (m_TakesLocalStructInLoop && (this->m_CodeSize <= MAX_IL_SIZE_IN_LOOP))
        {
            JITDUMP("\nThe call takes the address of a local struct in a loop\n");
            this->SetCandidate(InlineObservation::CALLSITE_IS_PROFITABLE_INLINE);
        }
        else if (m_ReturnsStructInLoop && !m_IsAboveBaseLimit)
        {
            JITDUMP("\nThe call returns a struct in a loop\n");
            this->SetCandidate(InlineObservation::CALLSITE_IS_PROFITABLE_INLINE);
        }
        else if (FoldsTestsInLoop())
        {
            JITDUMP("\nThe constant arguments of the call decide tests in a loop\n");
            this->SetCandidate(InlineObservation::CALLSITE_IS_PROFITABLE_INLINE);
        }
        else if (m_IsAboveBaseLimit)
        {
            this->SetFailure(InlineObservation::CALLSITE_NOT_PROFITABLE_INLINE);
        }
        else
        {
            TBase::DetermineProfitability(methodInfo);
        }
    }

#if defined(DEBUG)
    const char* GetName() const override
    {
        return "LocalStructInlinePolicy";
    }
#endif // defined(DEBUG)

private:
    static const unsigned MAX_BASIC_BLOCKS_IN_LOOP = 16;
    static const unsigned MAX_IL_SIZE_IN_LOOP      = 256;

    // With constant arguments that decide at least this many tests, the callee may have this many blocks, plus one for
    // each of the tests. ExtendedDefaultPolicy has the same limit.
    static const unsigned MIN_CONSTANT_TESTS             = 3;
    static const unsigned MAX_BASIC_BLOCKS_WITHOUT_TESTS = 7;

    // Whether constant arguments decide tests of the callee, and the call is in a loop.
    bool FoldsTestsInLoop() const
    {
        return !m_IsAboveBaseLimit && !this->m_IsNoReturn &&
               (this->m_CallsiteFrequency == InlineCallsiteFrequency::LOOP) &&
               (this->m_ConstantArgFeedsConstantTest >= MIN_CONSTANT_TESTS);
    }

    unsigned GetBaseMaxILSize() const;

    bool m_TakesLocalStructInLoop;
    bool m_ReturnsStructInLoop;
    bool m_IsAboveBaseLimit;
};

template <>
unsigned LocalStructInlinePolicy<DefaultPolicy>::GetBaseMaxILSize() const
{
    return m_RootCompiler->m_inlineStrategy->GetMaxInlineILSize();
}

template <>
unsigned LocalStructInlinePolicy<ExtendedDefaultPolicy>::GetBaseMaxILSize() const
{
    // With profile data, the policy has higher limits of its own.
    if (m_RootCompiler->fgHaveSufficientProfileWeights() ||
        (m_HasProfileWeights && m_RootCompiler->fgHaveTrustedProfileWeights()))
    {
        return UINT32_MAX;
    }
    return static_cast<unsigned>(JitConfig.JitExtDefaultPolicyMaxIL());
}

//------------------------------------------------------------------------
// GetLlvmInlinePolicy: Get the inline policy for the calls in a method
//
// Arguments:
//    compiler     - The compiler of the root method
//    isPrejitRoot - Whether the policy evaluates the root method itself
//
// Return Value:
//    The policy, or "nullptr" to use the one that the JIT picks by itself.
//
// Notes:
//    The base is the policy that the JIT picks for the mode. ExtendedDefaultPolicy is not used in the default mode, as
//    it makes some apps 3% to 5% larger. "OptimizationPreference=Size" doesn't get the rule: even with much lower
//    limits, it makes some apps almost 1% larger.
//
InlinePolicy* GetLlvmInlinePolicy(Compiler* compiler, bool isPrejitRoot)
{
    if (isPrejitRoot || (compiler->opts.compCodeOpt == Compiler::SMALL_CODE))
    {
        return nullptr;
    }
    if (compiler->opts.jitFlags->IsSet(JitFlags::JIT_FLAG_SPEED_OPT))
    {
        return new (compiler, CMK_Inlining) LocalStructInlinePolicy<ExtendedDefaultPolicy>(compiler, isPrejitRoot);
    }
    return new (compiler, CMK_Inlining) LocalStructInlinePolicy<DefaultPolicy>(compiler, isPrejitRoot);
}

//------------------------------------------------------------------------
// impNoteLocalStructInLoop: Note that a call in a loop takes the address
// of a local struct, or returns a struct through a buffer
//
// Arguments:
//    pInlineInfo  - The call, with its arguments
//    inlineResult - Receives the observations
//
void Compiler::impNoteLocalStructInLoop(InlineInfo* pInlineInfo, InlineResult* inlineResult)
{
    if (!pInlineInfo->iciBlock->HasFlag(BBF_BACKWARD_JUMP) || pInlineInfo->iciBlock->isRunRarely())
    {
        return;
    }
    if (pInlineInfo->iciCall->ShouldHaveRetBufArg())
    {
        inlineResult->Note(InlineObservation::CALLSITE_STRUCT_RETURN_IN_LOOP);
    }
    for (unsigned i = 0; i < pInlineInfo->argCnt; i++)
    {
        if (pInlineInfo->inlArgInfo[i].argIsByRefToStructLocal)
        {
            inlineResult->Note(InlineObservation::CALLSITE_LOCAL_STRUCT_IN_LOOP);
            return;
        }
    }
}
