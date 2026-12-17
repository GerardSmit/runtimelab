// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.CommandLine;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace ILCompiler
{
    internal sealed partial class Program
    {
        private static InstructionSetSupport GetNativeLlvmInstructionSetSupport(TargetArchitecture architecture, string instructionSet)
        {
            // Record the minimum CPU for startup and ILC without forwarding architecture-specific
            // instruction set bit positions to the universal JIT through OptimisticFlags.
            InstructionSetFlags required = default;
            if (!string.IsNullOrEmpty(instructionSet))
            {
                foreach (string name in instructionSet.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (name is "base" or "+base" or "-simd128")
                        continue;
                    if (architecture is TargetArchitecture.X86 or TargetArchitecture.X64 &&
                        name is "avx" or "+avx" or "avx2" or "+avx2" or "avx512" or "+avx512")
                    {
                        required.AddInstructionSet(InstructionSet.X64_AVX);
                        if (name is "avx2" or "+avx2" or "avx512" or "+avx512")
                            required.AddInstructionSet(InstructionSet.X64_AVX2);
                        if (name is "avx512" or "+avx512")
                            required.AddInstructionSet(InstructionSet.X64_AVX512);
                        continue;
                    }
                    if (name is "simd128" or "+simd128")
                        throw new CommandLineException("The simd128 instruction set requires a WebAssembly target.");
                    throw new CommandLineException($"Unsupported instruction set for native LLVM: {name}");
                }
            }

            return new InstructionSetSupport(required, default, default, default, architecture);
        }
    }
}
