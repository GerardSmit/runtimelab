// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysis.Llvm;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace ILCompiler
{
    internal partial class Program
    {
        private void InitializeLlvmCompilationOptions(CompilerTypeSystemContext context)
        {
            if (!context.Target.IsLlvmCodegen)
                return;

            context.InitializeLlvmCompilationOptions(
                Get(_command.LlvmMethodLevelVirtualUnwindModel),
                Get(_command.StackTraceData) switch
                {
                    null or "none" => false,
                    "frames" => true,
                    "lines" => true,
                    _ => throw new CommandLineException($"Unknown stack trace data: {Get(_command.StackTraceData)}"),
                },
                Get(_command.StackTraceData) == "lines",
                Get(_command.WasmGlobalBase));
            // TODO-LLVM: pass Int128 by value by default once the whole test matrix passes with it.
            bool int128ByValue = false;
            foreach (string option in Get(_command.CodegenOptions))
            {
                if (option.Equals("LlvmInt128ByValue=1", System.StringComparison.OrdinalIgnoreCase))
                    int128ByValue = true;
            }
            context.LlvmInt128ByValue = int128ByValue;
            context.LlvmStructClassifier = LlvmStructClassifiers.Create(context.Target, int128ByValue);
        }

        private static void AddInternalLlvmFeatureSwitches(CompilerTypeSystemContext context, Dictionary<string, bool> featureSwitches)
        {
            if (!context.Target.IsLlvmCodegen)
                return;

            featureSwitches["Internal.Runtime.PreciseVirtualUnwind"] =
                context.LlvmMethodLevelVirtualUnwindModel == LlvmMethodLevelVirtualUnwindModel.Precise;
        }

        private static void AddInternalLlvmSubstitutions(CompilerTypeSystemContext context, ref BodyAndFieldSubstitutions substitutions)
        {
            if (!context.Target.IsLlvmCodegen)
                return;

            TypeDesc targetType = context.SystemModule.GetType("System.Runtime"u8, "PreciseVirtualUnwindInfo"u8);
            MethodDesc target = targetType.GetKnownMethod("GetUnwindInfoViaAbsoluteValueLimit"u8, null);
            uint value = LlvmMethodPreciseVirtualUnwindInfoNode.GetUnwindInfoViaAbsoluteValueLimit(context);
            BodySubstitution substitution = BodySubstitution.Create((int)value);

            Dictionary<MethodDesc, BodySubstitution> addedSubstitutions = new() { [target] = substitution };
            if (context.Target.Architecture is TargetArchitecture.X86 or TargetArchitecture.X64)
            {
                // System.IO.Hashing assumes PCLMULQDQ also provides the SSE2 byte-shift APIs.
                // TODO-LLVM: Remove this substitution when the SSE2 family is implemented.
                MethodDesc hashingSupport = context.GetModuleForSimpleName("System.IO.Hashing", throwIfNotFound: false)
                    ?.GetType("System.IO.Hashing"u8, "VectorHelper"u8, throwIfNotFound: false)
                    ?.GetMethod("get_IsSupported"u8, null);
                if (hashingSupport != null)
                    addedSubstitutions[hashingSupport] = BodySubstitution.Create(0);
            }
            substitutions.AppendFrom(new BodyAndFieldSubstitutions(addedSubstitutions, []));
        }
    }

    internal partial class ILCompilerRootCommand
    {
        public Option<LlvmMethodLevelVirtualUnwindModel?> LlvmMethodLevelVirtualUnwindModel { get; } =
            new("--llvm-method-level-virtual-unwind-model", "--wasm-method-level-virtual-unwind-model") { Description = "LLVM method-level virtual unwind model override" };
        public Option<uint> WasmGlobalBase { get; } =
            new("--wasm-global-base") { Description = "WASM global base value" };

        private void InitializeLlvmOptions()
        {
            Options.Add(LlvmMethodLevelVirtualUnwindModel);
            Options.Add(WasmGlobalBase);
        }
    }
}
