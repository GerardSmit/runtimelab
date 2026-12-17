// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// This translation unit uses LLVM directly, without the JIT precompiled header.
#include "llvmconsole.h"

#ifdef FEATURE_LLVM_CONSOLE_OBJECTS
#include "llvm/IR/LegacyPassManager.h"
#include "llvm/IR/Verifier.h"
#include "llvm/MC/TargetRegistry.h"
#include "llvm/Passes/PassBuilder.h"
#include "llvm/Support/TargetSelect.h"
#include "llvm/Target/TargetMachine.h"
#include "../../../eng/embedded/psp/ExpandI64Shifts.h"
#include <mutex>

static void InitializeConsoleTargets()
{
    LLVMInitializePowerPCTargetInfo();
    LLVMInitializePowerPCTarget();
    LLVMInitializePowerPCTargetMC();
    LLVMInitializePowerPCAsmPrinter();
    LLVMInitializeMipsTargetInfo();
    LLVMInitializeMipsTarget();
    LLVMInitializeMipsTargetMC();
    LLVMInitializeMipsAsmPrinter();
    LLVMInitializeARMTargetInfo();
    LLVMInitializeARMTarget();
    LLVMInitializeARMTargetMC();
    LLVMInitializeARMAsmPrinter();
}
#endif

std::string EmitConsoleObject(llvm::Module& module, llvm::raw_pwrite_stream& output)
{
#ifndef FEATURE_LLVM_CONSOLE_OBJECTS
    return "Native console output requires an LLVM32 JIT built with the ARM, PowerPC and Mips backends";
#else
    static std::once_flag initialized;
    std::call_once(initialized, InitializeConsoleTargets);

    const llvm::Triple& triple = module.getTargetTriple();
    ConsoleCpu profile = GetConsoleCpu(triple);
    llvm::TargetOptions options;
    options.FunctionSections = true;
    options.DataSections = true;
    options.EmulatedTLS = profile != ConsoleCpu::Arm11;
    options.UseInitArray = profile != ConsoleCpu::PowerPC750;
    options.FloatABIType = llvm::FloatABI::Hard;
    const char* cpu;
    const char* features;
    switch (profile)
    {
        case ConsoleCpu::PowerPC750:
            cpu = "750";
            features = "+hard-float";
            break;
        case ConsoleCpu::Allegrex:
            cpu = "mips2";
            features = "+single-float,-fp64,+noabicalls";
            options.MCOptions.ABIName = "o32";
            break;
        case ConsoleCpu::Arm11:
            cpu = "mpcore";
            features = "+vfp2,+strict-align,-neon";
            break;
        case ConsoleCpu::CortexA9:
            cpu = "cortex-a9";
            features = "+thumb-mode,+neon";
            break;
        default:
            return "Unsupported console triple: " + triple.str();
    }

    std::string error;
    const llvm::Target* target = llvm::TargetRegistry::lookupTarget(triple, error);
    if (!target)
        return error;

    // TargetMachine and the analyses hold mutable state. Each module is emitted
    // independently and may run concurrently with the other partitions.
    std::unique_ptr<llvm::TargetMachine> machine(
        target->createTargetMachine(triple, cpu, features, options, llvm::Reloc::Static));
    if (!machine || machine->createDataLayout() != module.getDataLayout())
        return "Incompatible console data layout for " + triple.str();

    llvm::LoopAnalysisManager loops;
    llvm::FunctionAnalysisManager functions;
    llvm::CGSCCAnalysisManager sccs;
    llvm::ModuleAnalysisManager modules;
    llvm::PassBuilder builder(machine.get());
    builder.registerModuleAnalyses(modules);
    builder.registerCGSCCAnalyses(sccs);
    builder.registerFunctionAnalyses(functions);
    builder.registerLoopAnalyses(loops);
    builder.crossRegisterProxies(loops, functions, sccs, modules);
    auto pipeline = builder.buildPerModuleDefaultPipeline(llvm::OptimizationLevel::O2);
    // TODO-LLVM: Mask variable i64 shifts after optimization. Remove once MIPS
    // legalization masks the component shifts itself. See issue #404.
    if (profile == ConsoleCpu::Allegrex)
        pipeline.addPass(llvm::createModuleToFunctionPassAdaptor(ExpandI64Shifts()));
    pipeline.run(module, modules);
    if (llvm::verifyModule(module, &llvm::errs()))
        return "Invalid optimized console module: " + module.getName().str();

    llvm::legacy::PassManager codegen;
    if (machine->addPassesToEmitFile(codegen, output, nullptr, llvm::CodeGenFileType::ObjectFile))
        return "LLVM cannot emit an object for " + triple.str();
    codegen.run(module);
    return {};
#endif
}
