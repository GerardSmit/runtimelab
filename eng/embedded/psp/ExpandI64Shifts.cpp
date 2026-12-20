// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "ExpandI64Shifts.h"
#include "llvm/Plugins/PassPlugin.h"

extern "C" LLVM_ATTRIBUTE_WEAK PassPluginLibraryInfo llvmGetPassPluginInfo()
{
    return {LLVM_PLUGIN_API_VERSION, "ExpandI64Shifts", "1", [](PassBuilder& builder) {
                builder.registerOptimizerLastEPCallback(
                    [](ModulePassManager& passes, OptimizationLevel, ThinOrFullLTOPhase) {
                        passes.addPass(createModuleToFunctionPassAdaptor(ExpandI64Shifts()));
                    });
            }};
}
