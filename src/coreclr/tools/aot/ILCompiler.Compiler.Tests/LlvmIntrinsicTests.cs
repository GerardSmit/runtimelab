// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ILCompiler.DependencyAnalysis.Llvm;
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

        private static LlvmIntrinsicILProvider CreateProvider(EcmaModule coreLib, InstructionSetSupport support)
        {
            var features = new ExternSymbolMappedField(coreLib.Context.GetWellKnownType(WellKnownType.Int32), "g_cpuFeatures");
            return new LlvmIntrinsicILProvider(new HardwareIntrinsicILProvider(support, features, new NoFallback()), support);
        }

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

        [Theory]
        [InlineData(TargetArchitecture.X86)]
        [InlineData(TargetArchitecture.X64)]
        [InlineData(TargetArchitecture.ARM64)]
        public void RuntimeImportsUseNativeAbiOnlyForLeaves(TargetArchitecture arch)
        {
            EcmaModule coreLib = LoadCoreLib(arch);
            MetadataType imports = coreLib.GetType("System.Runtime"u8, "RuntimeImports"u8);
            int mathCount = 0;
            int thunkCount = 0;
            foreach (MethodDesc method in imports.GetMethods())
            {
                UnmanagedCallingConventions? convention = LlvmAbi.GetLeafImportConvention(method);
                if (method.IsInternalCall && method.Signature.ReturnType.Category is TypeFlags.Single or TypeFlags.Double)
                {
                    Assert.Equal(UnmanagedCallingConventions.Cdecl, convention);
                    mathCount++;
                }
                else if (method.GetName().StartsWith("RhpGet", StringComparison.Ordinal) &&
                         method.GetName().Contains("Thunk", StringComparison.Ordinal))
                {
                    Assert.Equal(arch == TargetArchitecture.X86 ? UnmanagedCallingConventions.Fastcall :
                        UnmanagedCallingConventions.Cdecl, convention);
                    thunkCount++;
                }
                else
                {
                    Assert.Null(convention);
                }
            }

            Assert.Equal(50, mathCount);
            Assert.Equal(6, thunkCount);
        }

        private static void AssertRequiredSupport(MethodDesc method, MethodIL body)
        {
            var reader = new ILReader(body.GetILBytes());
            MetadataType family = (MetadataType)method.OwningType;
            while (family.ContainingType is MetadataType parent)
                family = parent;
            bool sve = family.GetName().StartsWith("Sve", StringComparison.Ordinal);
            if (sve)
            {
                Assert.Equal(ILOpcode.ldloca_s, reader.ReadILOpcode());
                reader.Skip(ILOpcode.ldloca_s);
                Assert.Equal(ILOpcode.conv_u, reader.ReadILOpcode());
                Assert.Equal(ILOpcode.call, reader.ReadILOpcode());
                Assert.Equal("__naot_llvm_Sve_get_IsSupported", ((MethodDesc)body.GetObject(reader.ReadILToken())).GetName());
                Assert.Equal(ILOpcode.ldloc_0, reader.ReadILOpcode());
            }
            Assert.Equal(ILOpcode.ldc_i4_1, reader.ReadILOpcode());
            if (sve)
                Assert.Equal(ILOpcode.ceq, reader.ReadILOpcode());
            Assert.Equal(ILOpcode.ret, reader.ReadILOpcode());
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
                "X86Base" or "Sse" or "Sse2" or "Sse3" or "Ssse3" or "Sse41" or "Sse42" or "Popcnt" or "ArmBase" or "AdvSimd" or "Avx" => Support.Baseline,
                "Aes" when arch != TargetArchitecture.ARM64 => Support.Optional,
                "Fma" or "Avx2" or "Bmi1" or "Bmi2" or "Crc32" or "Sha256" or "Lzcnt" or "Pclmulqdq" or "X86Serialize" => Support.Optional,
                _ => Support.None
            };
        }

        private static LlvmIntrinsicILProvider CreateIsaProvider(EcmaModule coreLib, string preset, string exclude = "")
        {
            TargetArchitecture arch = coreLib.Context.Target.Architecture;
            var builder = new InstructionSetSupportBuilder(arch);
            foreach (string isa in preset.Split(','))
                Assert.True(builder.AddSupportedInstructionSet(isa));
            if (exclude.Length != 0)
                Assert.True(builder.RemoveInstructionSetSupport(exclude));
            Assert.True(builder.ComputeInstructionSetFlags(128, false, out var supported, out var unsupported,
                (specified, implied) => Assert.Fail($"{specified} requires {implied}")));
            return CreateProvider(coreLib, new InstructionSetSupport(supported, unsupported, arch));
        }

        [Theory]
        [InlineData("x86-64-v3", "", true, true)]
        [InlineData("avx512", "", true, true)]
        [InlineData("x86-64-v3", "avx2", false, false)]
        [InlineData("avx", "avx2", true, false)]
        [InlineData("x86-64-v2", "avx", false, false)]
        public void CpuPresetAndExclusionsApplyToManagedFamilies(string preset, string exclude, bool avx, bool avx2)
        {
            EcmaModule coreLib = LoadCoreLib(TargetArchitecture.X64);
            var provider = CreateIsaProvider(coreLib, preset, exclude);
            foreach (string family in new[] { "Avx", "Avx2", "Fma", "Bmi1", "Bmi2", "Lzcnt" })
            {
                var type = coreLib.GetType("System.Runtime.Intrinsics.X86"u8, System.Text.Encoding.UTF8.GetBytes(family));
                bool supported = family == "Avx" ? avx : avx2;
                MethodDesc getter = type.GetMethod("get_IsSupported"u8, null);
                var reader = new ILReader(provider.GetMethodIL(getter).GetILBytes());
                Assert.Equal(supported ? ILOpcode.ldc_i4_1 : ILOpcode.ldc_i4_0, reader.ReadILOpcode());
                if (supported)
                    continue;

                foreach (MethodDesc method in type.GetMethods())
                {
                    if (!method.Signature.IsStatic || method == getter)
                        continue;
                    MethodIL body = provider.GetMethodIL(method);
                    reader = new ILReader(body.GetILBytes());
                    Assert.Equal(ILOpcode.call, reader.ReadILOpcode());
                    Assert.Equal("ThrowPlatformNotSupportedException", ((MethodDesc)body.GetObject(reader.ReadILToken())).GetName());
                }
            }
        }

        [Theory]
        [InlineData(TargetArchitecture.X86, "Avx", 243)]
        [InlineData(TargetArchitecture.X64, "Avx", 243)]
        [InlineData(TargetArchitecture.X86, "Avx2", 393)]
        [InlineData(TargetArchitecture.X64, "Avx2", 393)]
        [InlineData(TargetArchitecture.X86, "Fma", 32)]
        [InlineData(TargetArchitecture.X64, "Fma", 32)]
        [InlineData(TargetArchitecture.X64, "Avx512F", 990)]
        [InlineData(TargetArchitecture.X86, "Avx512F", 976)]
        [InlineData(TargetArchitecture.X64, "Avx512BW", 248)]
        [InlineData(TargetArchitecture.X64, "Avx512CD", 24)]
        [InlineData(TargetArchitecture.X64, "Avx512DQ", 127)]
        [InlineData(TargetArchitecture.X64, "Avx512Vbmi", 18)]
        [InlineData(TargetArchitecture.X64, "Avx512Vbmi2", 48)]
        [InlineData(TargetArchitecture.X64, "Avx512Bmm", 7)]
        [InlineData(TargetArchitecture.X86, "Avx512Bmm", 7)]
        [InlineData(TargetArchitecture.X64, "Aes", 6, "aes")]
        [InlineData(TargetArchitecture.X64, "Pclmulqdq", 6, "aes_v512")]
        [InlineData(TargetArchitecture.X64, "Gfni", 9, "gfni_v512")]
        [InlineData(TargetArchitecture.X64, "AvxVnni", 12, "avxvnni,avx512v3")]
        [InlineData(TargetArchitecture.X64, "AvxVnniInt8", 18, "avxvnniint,avxvnniint_v512")]
        [InlineData(TargetArchitecture.X64, "AvxVnniInt16", 18, "avxvnniint,avxvnniint_v512")]
        [InlineData(TargetArchitecture.X64, "Avx10v1", 803, "avx10v1")]
        [InlineData(TargetArchitecture.X64, "Avx10v2", 29, "avx10v2")]
        [InlineData(TargetArchitecture.X86, "Avx10v1", 789, "avx10v1")]
        [InlineData(TargetArchitecture.X86, "Avx10v2", 29, "avx10v2")]
        [InlineData(TargetArchitecture.ARM64, "Aes", 8, "aes")]
        [InlineData(TargetArchitecture.ARM64, "Crc32", 10, "crc")]
        [InlineData(TargetArchitecture.ARM64, "Dp", 12, "dotprod")]
        [InlineData(TargetArchitecture.ARM64, "Rdm", 36, "rdma")]
        [InlineData(TargetArchitecture.ARM64, "Sha1", 6, "sha1")]
        [InlineData(TargetArchitecture.ARM64, "Sha256", 4, "sha2")]
        [InlineData(TargetArchitecture.ARM64, "Sha3", 18, "sha3")]
        [InlineData(TargetArchitecture.ARM64, "Sm4", 2, "sm4")]
        [InlineData(TargetArchitecture.ARM64, "Sve", 1592, "sve")]
        [InlineData(TargetArchitecture.ARM64, "Sve2", 913, "sve2")]
        [InlineData(TargetArchitecture.ARM64, "SveSha3", 2, "sve_sha3")]
        [InlineData(TargetArchitecture.ARM64, "SveSm4", 2, "sve_sm4")]
        [InlineData(TargetArchitecture.X64, "Sse42", 5)]
        [InlineData(TargetArchitecture.X86, "Sse42", 4)]
        public void ExplicitIsaLowersEveryOverload(TargetArchitecture arch, string family, int expected, string preset = null)
        {
            EcmaModule coreLib = LoadCoreLib(arch);
            var provider = CreateIsaProvider(coreLib, preset ?? (family == "Avx512Bmm" ? "avx512bmm" : "avx512v3"));
            string ns = arch == TargetArchitecture.ARM64 ? "System.Runtime.Intrinsics.Arm" : "System.Runtime.Intrinsics.X86";
            IEnumerable<MethodDesc> methods = coreLib.GetAllTypes().Where(type =>
            {
                MetadataType root = type;
                while (root.ContainingType is MetadataType parent)
                    root = parent;
                return root.GetNamespace() == ns && root.GetName() == family &&
                    InstructionSetSupport.GetHardwareIntrinsicId(arch, type) != "";
            }).SelectMany(type => type.GetMethods());

            int count = 0;
            foreach (MethodDesc method in methods)
            {
                if (!method.Signature.IsStatic)
                    continue;
                MethodIL body = provider.GetMethodIL(method);
                var reader = new ILReader(body.GetILBytes());
                if (method.GetName() == "get_IsSupported")
                {
                    AssertRequiredSupport(method, body);
                    continue;
                }
                if (family == "Avx10v2" && method.GetName() is "MinMax" or "MinMaxScalar")
                {
                    reader.Skip(reader.ReadILOpcode()); // control argument
                    Assert.Equal(ILOpcode.ldc_i4_s, reader.ReadILOpcode());
                    Assert.Equal(31, reader.ReadILByte());
                    ILOpcode branch = reader.ReadILOpcode();
                    Assert.True(branch is ILOpcode.ble_un or ILOpcode.ble_un_s);
                    reader.Skip(branch);
                    Assert.Equal(ILOpcode.call, reader.ReadILOpcode());
                    Assert.Equal("ThrowArgumentOutOfRangeException", ((MethodDesc)body.GetObject(reader.ReadILToken())).GetName());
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
                    lowered |= callee.GetName().StartsWith($"__naot_llvm_{family}_", StringComparison.Ordinal) &&
                        callee.GetName() != "__naot_llvm_Sve_get_IsSupported";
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
        public void VectorWidthsMatchTarget(TargetArchitecture arch)
        {
            EcmaModule coreLib = LoadCoreLib(arch);
            foreach (int width in new[] { 64, 256, 512 })
            {
                string name = $"Vector{width}";
                var type = coreLib.GetType("System.Runtime.Intrinsics"u8, System.Text.Encoding.UTF8.GetBytes(name));
                MethodDesc getter = type.GetMethod("get_IsHardwareAccelerated"u8, null);
                InstructionSetFlags flags = default;
                if (arch != TargetArchitecture.ARM64)
                {
                    flags.AddInstructionSet(InstructionSet.X64_AVX);
                    flags.AddInstructionSet(InstructionSet.X64_AVX2);
                    flags.AddInstructionSet(InstructionSet.X64_AVX512);
                }
                var baseline = CreateProvider(coreLib, new InstructionSetSupport(default, default, arch));
                bool small = width == 64 && arch == TargetArchitecture.ARM64;
                Assert.Equal(small ? ILOpcode.ldc_i4_1 : ILOpcode.ldc_i4_0, new ILReader(baseline.GetMethodIL(getter).GetILBytes()).ReadILOpcode());
                var provider = CreateProvider(coreLib, new InstructionSetSupport(flags, default, arch));
                bool accelerated = small || (width != 64 && arch != TargetArchitecture.ARM64);
                Assert.Equal(accelerated ? ILOpcode.ldc_i4_1 : ILOpcode.ldc_i4_0, new ILReader(provider.GetMethodIL(getter).GetILBytes()).ReadILOpcode());
                if (!accelerated)
                    continue;

                var generic = coreLib.GetType("System.Runtime.Intrinsics"u8, System.Text.Encoding.UTF8.GetBytes(name + "`1"));
                int count = 0;
                foreach (WellKnownType lane in new[] { WellKnownType.Byte, WellKnownType.SByte, WellKnownType.Int16, WellKnownType.UInt16,
                    WellKnownType.Int32, WellKnownType.UInt32, WellKnownType.Int64, WellKnownType.UInt64, WellKnownType.IntPtr,
                    WellKnownType.UIntPtr, WellKnownType.Single, WellKnownType.Double })
                {
                    var vector = generic.MakeInstantiatedType(coreLib.Context.GetWellKnownType(lane));
                    foreach (MethodDesc method in vector.GetMethods())
                    {
                        MethodSignature sig = method.Signature;
                        if (sig.Length != 2 || sig[0] != vector || sig[1] != vector || sig.ReturnType != vector ||
                            (method.GetName() == "op_Division" && lane is not (WellKnownType.Single or WellKnownType.Double)))
                            continue;
                        if (!method.GetName().StartsWith("op_", StringComparison.Ordinal))
                            continue;
                        MethodIL body = provider.GetMethodIL(method);
                        var reader = new ILReader(body.GetILBytes());
                        while (reader.HasNext)
                        {
                            ILOpcode op = reader.ReadILOpcode();
                            if (op == ILOpcode.call)
                            {
                                Assert.StartsWith("__naot_llvm_Vector_op_", ((MethodDesc)body.GetObject(reader.ReadILToken())).GetName());
                                count++;
                            }
                            else
                                reader.Skip(op);
                        }
                    }
                }
                Assert.Equal(74, count);
            }
        }

        [Theory]
        [InlineData(TargetArchitecture.X86, 3595)]
        [InlineData(TargetArchitecture.X64, 3656)]
        [InlineData(TargetArchitecture.ARM64, 5251)]
        public void EveryRequiredIsaHasABody(TargetArchitecture arch, int expected)
        {
            EcmaModule coreLib = LoadCoreLib(arch);
            // Enable every mapped ISA together to audit the backend independently of CPU presets.
            InstructionSetFlags flags = default;
            foreach (var info in InstructionSetFlags.ArchitectureToValidInstructionSets(arch))
                if (info.ManagedName != "")
                    flags.AddInstructionSet(info.InstructionSet);

            var provider = CreateProvider(coreLib, new InstructionSetSupport(flags, default, arch));
            int count = 0;
            foreach (EcmaType type in coreLib.GetAllTypes())
            {
                if (InstructionSetSupport.GetHardwareIntrinsicId(arch, type) == "")
                    continue;

                foreach (EcmaMethod method in type.GetMethods().OfType<EcmaMethod>())
                {
                    if (!method.Signature.IsStatic || !method.Attributes.HasFlag(System.Reflection.MethodAttributes.Public))
                        continue;

                    MethodIL body = provider.GetMethodIL(method);
                    var reader = new ILReader(body.GetILBytes());
                    if (method.GetName() == "get_IsSupported")
                    {
                        AssertRequiredSupport(method, body);
                        continue;
                    }

                    bool implemented = false;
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
                        implemented |= callee.GetName().StartsWith("__naot_llvm_", StringComparison.Ordinal) ||
                            callee.OwningType is MetadataType owner && owner.Name == "BitOperations"u8;
                    }
                    Assert.True(implemented, method.ToString());
                    count++;
                }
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
            var builder = new InstructionSetSupportBuilder(arch);
            bool arm = arch == TargetArchitecture.ARM64;
            Assert.True(builder.AddSupportedInstructionSet(arm ? "neon" : "avx"));
            Assert.True(builder.ComputeInstructionSetFlags(128, false, out var required, out var excluded, null));
            foreach (string isa in arm ? new[] { "crc", "sha2" } : new[] { "avx2", "aes", "x86serialize" })
                Assert.True(builder.AddSupportedInstructionSet(isa));
            Assert.True(builder.ComputeInstructionSetFlags(128, false, out var optimistic, out _, null));
            var provider = CreateProvider(coreLib, new InstructionSetSupport(required, excluded, optimistic, default, arch));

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

                    MethodIL body = provider.GetMethodIL(method);
                    byte[] il = body.GetILBytes();
                    var reader = new ILReader(il);
                    if (method.GetName() == "get_IsSupported")
                    {
                        getters++;
                        if (support == Support.Optional)
                        {
                            Assert.Equal(ILOpcode.ldsfld, reader.ReadILOpcode());
                            var field = Assert.IsType<ExternSymbolMappedField>(body.GetObject(reader.ReadILToken()));
                            Assert.Equal("g_cpuFeatures", field.SymbolName);
                            reader.Skip(reader.ReadILOpcode());
                            Assert.Equal(ILOpcode.and, reader.ReadILOpcode());
                            Assert.Equal(ILOpcode.ldc_i4_0, reader.ReadILOpcode());
                            Assert.Equal(ILOpcode.cgt_un, reader.ReadILOpcode());
                        }
                        else
                        {
                            Assert.Equal(support == Support.Baseline ? ILOpcode.ldc_i4_1 : ILOpcode.ldc_i4_0, reader.ReadILOpcode());
                        }
                        Assert.Equal(ILOpcode.ret, reader.ReadILOpcode());
                        Assert.False(reader.HasNext);
                    }
                    // The import that the managed body of "X86Base.CpuId" calls is not an intrinsic.
                    else if (support == Support.None || method.IsPInvoke)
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
