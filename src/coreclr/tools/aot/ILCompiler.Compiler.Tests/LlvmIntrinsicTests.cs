// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using Xunit;

namespace ILCompiler.Compiler.Tests
{
    // Run with eng/pipelines/runtimelab/test-intrinsics.ps1. The target assemblies are metadata
    // inputs, so the host can check every overload without executing foreign instructions.
    public partial class LlvmIntrinsicTests
    {
        private sealed class NoFallback : ILProvider
        {
            public override MethodIL GetMethodIL(MethodDesc method) =>
                throw new InvalidOperationException($"Unexpected fallback to the recursive body of {method}");
        }

        private readonly LlvmIntrinsicILProvider _provider = new LlvmIntrinsicILProvider(new NoFallback());

        private static EcmaModule LoadCoreLib(TargetArchitecture arch)
        {
            var target = new TargetDetails(arch, TargetOS.Windows, TargetAbi.NativeAot, llvmCodegen: true);
            var context = new CompilerTypeSystemContext(target, SharedGenericsMode.CanonicalReferenceTypes, DelegateFeature.All);
            string file = Path.Combine(AppContext.BaseDirectory, "intrinsics", arch.ToString().ToLowerInvariant() + ".dll");
            context.InputFilePaths = new Dictionary<string, string> { { "System.Private.CoreLib", file } };
            context.ReferenceFilePaths = new Dictionary<string, string>();
            context.SetSystemModule(context.GetModuleForSimpleName("System.Private.CoreLib"));
            return (EcmaModule)context.SystemModule;
        }

        private enum Support { None, Baseline, Optional }

        private static Support ExpectedSupport(MetadataType type, TargetArchitecture arch)
        {
            if (type.ContainingType is MetadataType parent)
            {
                if (parent.ContainingType != null || arch == TargetArchitecture.X86 ||
                    type.GetName() != (arch == TargetArchitecture.ARM64 ? "Arm64" : "X64"))
                    return Support.None;
                type = parent;
            }

            return type.GetName() switch
            {
                "X86Base" or "Sse" or "Sse2" or "Sse3" or "Ssse3" or "Sse41" or "Sse42" or "Popcnt" or "ArmBase" or "AdvSimd" => Support.Baseline,
                "Aes" when arch != TargetArchitecture.ARM64 => Support.Optional,
                "Bmi1" or "Bmi2" or "Crc32" or "Sha256" or "Lzcnt" or "Pclmulqdq" or "X86Serialize" => Support.Optional,
                _ => Support.None
            };
        }

        [Theory]
        [InlineData(TargetArchitecture.X86, "Avx", 243)]
        [InlineData(TargetArchitecture.X64, "Avx", 243)]
        [InlineData(TargetArchitecture.X86, "Avx2", 393)]
        [InlineData(TargetArchitecture.X64, "Avx2", 393)]
        public void ExplicitIsaLowersEveryOverload(TargetArchitecture arch, string family, int expected)
        {
            EcmaModule coreLib = LoadCoreLib(arch);
            InstructionSetFlags flags = default;
            flags.AddInstructionSet(InstructionSet.X64_AVX);
            if (family == "Avx2")
                flags.AddInstructionSet(InstructionSet.X64_AVX2);
            var provider = new LlvmIntrinsicILProvider(new NoFallback(), new InstructionSetSupport(flags, default, arch));
            var type = coreLib.GetType("System.Runtime.Intrinsics.X86"u8, System.Text.Encoding.UTF8.GetBytes(family));
            int count = 0;
            foreach (MethodDesc method in type.GetMethods())
            {
                if (!method.Signature.IsStatic)
                    continue;
                MethodIL body = provider.GetMethodIL(method);
                var reader = new ILReader(body.GetILBytes());
                if (method.GetName() == "get_IsSupported")
                {
                    Assert.Equal(ILOpcode.ldc_i4_1, reader.ReadILOpcode());
                    continue;
                }
                bool lowered = false;
                while (reader.HasNext)
                {
                    ILOpcode opcode = reader.ReadILOpcode();
                    if (opcode != ILOpcode.call)
                    {
                        reader.Skip(opcode);
                        continue;
                    }
                    var callee = (MethodDesc)body.GetObject(reader.ReadILToken());
                    Assert.NotSame(method, callee);
                    lowered |= callee.GetName().StartsWith($"__naot_llvm_{family}_", StringComparison.Ordinal);
                }
                Assert.True(lowered, method.ToString());
                count++;
            }
            Assert.Equal(expected, count);
        }

        [Theory]
        [InlineData(TargetArchitecture.X86)]
        [InlineData(TargetArchitecture.X64)]
        [InlineData(TargetArchitecture.ARM64)]
        public void EveryIsaMethodHasAnImplementationOrThrows(TargetArchitecture arch)
        {
            EcmaModule coreLib = LoadCoreLib(arch);
            string ns = arch == TargetArchitecture.ARM64 ? "System.Runtime.Intrinsics.Arm" : "System.Runtime.Intrinsics.X86";
            MethodDesc throwHelper = coreLib.GetType("Internal.Runtime.CompilerHelpers"u8, "ThrowHelpers"u8)
                .GetMethod("ThrowPlatformNotSupportedException"u8, null);
            int supported = 0, unsupported = 0, getters = 0;

            foreach (EcmaType type in coreLib.GetAllTypes())
            {
                MetadataType family = type;
                while (family.ContainingType is MetadataType parent)
                    family = parent;
                if (family.GetNamespace() != ns)
                    continue;

                Support support = ExpectedSupport(type, arch);
                foreach (MethodDesc method in type.GetMethods())
                {
                    if (!method.Signature.IsStatic)
                        continue;

                    MethodIL body = _provider.GetMethodIL(method);
                    byte[] il = body.GetILBytes();
                    var reader = new ILReader(il);
                    if (method.GetName() == "get_IsSupported")
                    {
                        getters++;
                        if (support == Support.Optional)
                        {
                            Assert.Equal(ILOpcode.call, reader.ReadILOpcode());
                            var probe = (MethodDesc)body.GetObject(reader.ReadILToken());
                            Assert.Equal("get_IsSupported", probe.GetName());
                            Assert.Equal(family.GetName(), ((MetadataType)probe.OwningType).GetName());
                            Assert.Equal("System.Runtime.Intrinsics.Llvm", ((MetadataType)probe.OwningType).GetNamespace());
                        }
                        else
                        {
                            Assert.Equal(support == Support.Baseline ? ILOpcode.ldc_i4_1 : ILOpcode.ldc_i4_0, reader.ReadILOpcode());
                        }
                        Assert.Equal(ILOpcode.ret, reader.ReadILOpcode());
                        Assert.False(reader.HasNext);
                    }
                    else if (support == Support.None)
                    {
                        unsupported++;
                        Assert.Equal(ILOpcode.call, reader.ReadILOpcode());
                        Assert.Same(throwHelper, body.GetObject(reader.ReadILToken()));
                        ILOpcode branch = reader.ReadILOpcode();
                        Assert.True(branch is ILOpcode.br or ILOpcode.br_s);
                        Assert.Equal(0, reader.ReadBranchDestination(branch));
                        Assert.False(reader.HasNext);
                    }
                    else
                    {
                        supported++;
                        bool guarded = false, implemented = false;
                        while (reader.HasNext)
                        {
                            ILOpcode op = reader.ReadILOpcode();
                            if (op != ILOpcode.call)
                            {
                                reader.Skip(op);
                                continue;
                            }

                            var callee = (MethodDesc)body.GetObject(reader.ReadILToken());
                            Assert.NotSame(method, callee);
                            if (callee == throwHelper)
                                guarded = true;
                            else if (callee.GetName() != "get_IsSupported")
                                implemented = true;
                        }
                        Assert.True(implemented, method.ToString());
                        Assert.Equal(support == Support.Optional, guarded);
                    }
                }
            }

            // Reject a test fixture built for the wrong ISA or with the stub source files.
            Assert.True(getters > 0 && supported > 0 && unsupported > 0);
        }
    }
}
