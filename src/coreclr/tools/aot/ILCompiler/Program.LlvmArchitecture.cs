// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.CommandLine;
using Internal.TypeSystem;

namespace ILCompiler
{
    internal sealed partial class Program
    {
        private static InstructionSetSupport GetNativeLlvmInstructionSetSupport(TargetArchitecture architecture, string instructionSet)
        {
            // The LLVM JIT selects native instructions from its target triple. RyuJIT's
            // architecture-dependent bit positions cannot be sent to a universal JIT.
            if (!string.IsNullOrEmpty(instructionSet))
            {
                foreach (string name in instructionSet.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (name is "base" or "+base" or "-simd128")
                        continue;
                    if (name is "simd128" or "+simd128")
                        throw new CommandLineException("The simd128 instruction set requires a WebAssembly target.");
                    throw new CommandLineException($"Unsupported instruction set for native LLVM: {name}");
                }
            }

            return new InstructionSetSupport(default, default, architecture);
        }
    }
}
