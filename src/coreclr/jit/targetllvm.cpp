// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/*****************************************************************************/

#include "jitpch.h"
#ifdef _MSC_VER
#pragma hdrstop
#endif

#include "llvm.h"
#include "target.h"

const char*            Target::g_tgtCPUName           = TARGET_POINTER_SIZE == 8 ? "llvm64" : "llvm32";
const Target::ArgOrder Target::g_tgtArgOrder          = ARG_ORDER_R2L;
const Target::ArgOrder Target::g_tgtUnmanagedArgOrder = ARG_ORDER_R2L;

// clang-format on

const regNumber intArgRegs[] = { REG_STK };
const regNumber fltArgRegs[] = { REG_STK };

//-----------------------------------------------------------------------------
// LlvmClassifier:
//   The shared importer uses this classifier before LLVM selects a platform ABI.
//
// Parameters:
//   info - Info about the method being classified.
//
LlvmClassifier::LlvmClassifier(const ClassifierInfo& info)
    : m_info(info)
{
}

//-----------------------------------------------------------------------------
// Classify:
//   Classify a parameter for the LLVM importer.
//
// Parameters:
//   comp           - Compiler instance
//   type           - The type of the parameter
//   structLayout   - The layout of the struct. Expected to be non-null if
//                    varTypeIsStruct(type) is true.
//   wellKnownParam - Well known type of the parameter (if it may affect its ABI classification)
//
// Returns:
//   Classification information for the parameter.
//
ABIPassingInformation LlvmClassifier::Classify(Compiler*    comp,
                                               var_types    type,
                                               ClassLayout* structLayout,
                                               WellKnownArg wellKnownParam)
{
    bool passedByRef = false;
    if (varTypeIsStruct(type)) // Including SIMD types, which use the struct ABI.
    {
        structPassingKind wbPassStruct;
        type = comp->m_llvm->GetArgTypeForStruct(structLayout->GetClassHandle(), m_info.CallConv, &wbPassStruct);
        passedByRef = wbPassStruct == structPassingKind::SPK_ByReference;
    }

    // A struct can be smaller than the primitive type that passes it.
    unsigned typeSize = ((structLayout != nullptr) && !passedByRef) ? structLayout->GetSize() : genTypeSize(type);

    ABIPassingSegment segment = ABIPassingSegment::OnStack(m_stackArgSize, 0, typeSize);
    m_stackArgSize += roundUp(typeSize, TARGET_POINTER_SIZE); // We will effect alignment on the "stack" sizes.

    return ABIPassingInformation::FromSegment(comp, passedByRef, segment);
}

//------------------------------------------------------------------------
// considerGuardedDevirtualizationByMethod: expand a call with a known set of classes by the methods that can be
//    called, when some of the classes share a method, and a call without such a set by the method of a likely class.
//
// Arguments:
//    call       - potential guarded devirtualization candidate
//    baseMethod - target method of the call
//    baseClass  - class that introduced the target method
//    context    - context handle for the call
//
// Return Value:
//    Whether the call is handled here. If not, no candidates have been added to it.
//
// Notes:
//    One group of classes with the same method can do without a type check, as the last candidate of an exact
//    guarded devirtualization. Every class outside of that group needs its own check.
//
//    Size-optimized code makes the virtual call: more calls inline or check here than without the sharing.
//
bool Compiler::considerGuardedDevirtualizationByMethod(GenTreeCall*           call,
                                                       CORINFO_METHOD_HANDLE  baseMethod,
                                                       CORINFO_CLASS_HANDLE   baseClass,
                                                       CORINFO_CONTEXT_HANDLE context)
{
    if (compCodeOpt() == SMALL_CODE)
    {
        return false;
    }

    const int maxClasses    = 16;
    const int maxTypeChecks = min(getGDVMaxTypeChecks(), MAX_GDV_TYPE_CHECKS);

    CORINFO_CLASS_HANDLE classes[maxClasses];
    const int            numClasses = info.compCompHnd->getExactClasses(baseClass, maxClasses, classes);

    if ((numClasses < 0) && (maxTypeChecks > 0))
    {
        CORINFO_DEVIRTUALIZATION_INFO dvInfo;
        dvInfo.objClass                    = m_llvm->GetLikelyClass(baseMethod, &dvInfo.virtualMethod);
        dvInfo.context                     = nullptr;
        dvInfo.pResolvedTokenVirtualMethod = nullptr;

        if ((dvInfo.objClass == NO_CLASS_HANDLE) || !info.compCompHnd->resolveVirtualMethod(&dvInfo))
        {
            return false;
        }

        // All other classes still make the original call.
        const unsigned likelihood = 70;
        addGuardedDevirtualizationCandidate(call, dvInfo.devirtualizedMethod, dvInfo.objClass,
                                            dvInfo.tokenLookupContext,
                                            info.compCompHnd->getMethodAttribs(dvInfo.devirtualizedMethod),
                                            info.compCompHnd->getClassAttribs(dvInfo.objClass), likelihood,
                                            &dvInfo.instParamLookup, baseMethod,
                                            &dvInfo.resolvedTokenDevirtualizedMethod,
                                            &dvInfo.resolvedTokenDevirtualizedUnboxedMethod);
        return true;
    }

    // Nothing to share.
    if (numClasses <= 1)
    {
        return false;
    }

    assert(numClasses <= maxClasses);

    CORINFO_DEVIRTUALIZATION_INFO* const dvInfos =
        getAllocator(CMK_Inlining).allocate<CORINFO_DEVIRTUALIZATION_INFO>(numClasses);

    // The index of the first class with the same method, and the number of such classes for that index.
    int groups[maxClasses];
    int groupSizes[maxClasses] = {};
    int lastGroup              = 0;

    for (int i = 0; i < numClasses; i++)
    {
        CORINFO_DEVIRTUALIZATION_INFO& dvInfo = dvInfos[i];
        dvInfo.virtualMethod                  = baseMethod;
        dvInfo.objClass                       = classes[i];
        dvInfo.context                        = context;
        dvInfo.pResolvedTokenVirtualMethod    = nullptr;

        if (!info.compCompHnd->resolveVirtualMethod(&dvInfo))
        {
            return false;
        }

        groups[i] = i;
        for (int j = 0; j < i; j++)
        {
            if ((dvInfos[j].devirtualizedMethod == dvInfo.devirtualizedMethod) &&
                (dvInfos[j].tokenLookupContext == dvInfo.tokenLookupContext))
            {
                groups[i] = j;
                break;
            }
        }

        groupSizes[groups[i]]++;
    }

    for (int i = 1; i < numClasses; i++)
    {
        if (groupSizes[i] > groupSizes[lastGroup])
        {
            lastGroup = i;
        }
    }

    if (groupSizes[lastGroup] == 1)
    {
        return false;
    }

    const int numCandidates = numClasses - groupSizes[lastGroup] + 1;
    if (numCandidates > maxTypeChecks)
    {
        JITDUMP("Too many type checks needed for %d classes implementing %s (%d > %d)\n", numClasses,
                eeGetClassName(baseClass), numCandidates, maxTypeChecks);
        return false;
    }

    // The classes that need a check, in order, followed by the group that does not.
    int candidates[MAX_GDV_TYPE_CHECKS];
    int count = 0;
    for (int i = 0; i < numClasses; i++)
    {
        if (groups[i] != lastGroup)
        {
            candidates[count++] = i;
        }
    }
    candidates[count++] = lastGroup;
    assert(count == numCandidates);

    // Likelihoods are proportional to the number of classes. The first candidate gets the rounding error.
    unsigned likelihoods[MAX_GDV_TYPE_CHECKS];
    unsigned remainingLikelihood = 100;
    for (int i = 0; i < numCandidates; i++)
    {
        const int weight = (i == numCandidates - 1) ? groupSizes[lastGroup] : 1;
        likelihoods[i]   = 100 * weight / numClasses;
        remainingLikelihood -= likelihoods[i];
    }
    likelihoods[0] += remainingLikelihood;

    for (int i = 0; i < numCandidates; i++)
    {
        CORINFO_DEVIRTUALIZATION_INFO& dvInfo = dvInfos[candidates[i]];
        const CORINFO_CLASS_HANDLE     cls    = classes[candidates[i]];

        addGuardedDevirtualizationCandidate(call, dvInfo.devirtualizedMethod, cls, dvInfo.tokenLookupContext,
                                            info.compCompHnd->getMethodAttribs(dvInfo.devirtualizedMethod),
                                            info.compCompHnd->getClassAttribs(cls), likelihoods[i],
                                            &dvInfo.instParamLookup, baseMethod,
                                            &dvInfo.resolvedTokenDevirtualizedMethod,
                                            &dvInfo.resolvedTokenDevirtualizedUnboxedMethod);
    }

    if (call->GetInlineCandidatesCount() == numCandidates)
    {
        call->GetGDVCandidateInfo((uint8_t)(numCandidates - 1))->guardedClassIsShared = true;
        call->gtCallMoreFlags |= GTF_CALL_M_GUARDED_DEVIRT_EXACT;
    }

    return true;
}

//------------------------------------------------------------------------
// optIsInvertedLoopUseful: decide whether to invert a loop before LLVM does.
//
// Arguments:
//    loop - the loop
//
// Return Value:
//    Whether the JIT should invert the loop.
//
// Notes:
//    LLVM inverts loops itself, and finds better addresses in a loop whose condition was not copied before. So the
//    JIT inverts only these loops:
//    - Loops with a bounds check or a call. Cloning a loop to remove its bounds checks and moving calls of helpers
//      out of it need the inverted form.
//    - In size-optimized code for native targets, also the loops without them that have more than one exit. These are
//      mostly searches, which leave the loop at the element they look for, and they are faster in the inverted form.
//    - In size-optimized WASM code, only loops with a call of a helper without side effects, such as the one that gets
//      the address of a static field. The call can move out of the loop, and is many times slower inside of it. All
//      other inverted loops make the code larger.
//
bool Compiler::optIsInvertedLoopUseful(FlowGraphNaturalLoop* loop)
{
    const bool optimizeSize = opts.compCodeOpt == SMALL_CODE; // "compCodeOpt()" is always BLENDED_CODE.

    // TARGET_WASM is defined for all LLVM targets.
    if (optimizeSize && m_llvm->IsWasmTarget())
    {
        return optLoopComplexityExceeds(loop, 0, [](GenTree* tree) -> unsigned {
            return (tree->IsHelperCall() && s_helperCallProperties.IsPure(tree->AsCall()->GetHelperNum())) ? 1 : 0;
        });
    }

    if (optLoopComplexityExceeds(loop, 0, [](GenTree* tree) -> unsigned {
        return tree->OperIs(GT_BOUNDS_CHECK, GT_CALL) ? 1 : 0;
    }))
    {
        return true;
    }

    return optimizeSize && (loop->ExitEdges().size() > 1);
}
