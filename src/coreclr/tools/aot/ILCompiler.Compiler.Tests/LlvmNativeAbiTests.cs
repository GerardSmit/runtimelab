// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using ILCompiler.DependencyAnalysis.Llvm;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using Xunit;
using static ILCompiler.DependencyAnalysis.Llvm.LlvmValueType;

namespace ILCompiler.Compiler.Tests
{
    public class LlvmNativeAbiTests
    {
        [Theory]
        [InlineData(TargetArchitecture.X64, TargetOS.OSX, false)]
        [InlineData(TargetArchitecture.ARM64, TargetOS.OSX, true)]
        [InlineData(TargetArchitecture.X64, TargetOS.Linux, true)]
        [InlineData(TargetArchitecture.ARM, TargetOS.Linux, false)]
        [InlineData(TargetArchitecture.Wasm64, TargetOS.Wasi, false)]
        public void RelativePointersMatchObjectFormat(TargetArchitecture architecture, TargetOS os, bool supported)
        {
            var target = new TargetDetails(architecture, os, TargetAbi.NativeAot, llvmCodegen: true);
            Assert.Equal(supported, target.SupportsRelativePointers);
        }

        [Theory]
        [InlineData(TargetArchitecture.X64, TargetOS.Windows, I32, I64, Void, Void, Void)]
        [InlineData(TargetArchitecture.X64, TargetOS.Linux, Float, I64, DoubleI64, DoubleFloat, Void)]
        [InlineData(TargetArchitecture.X64, TargetOS.OSX, Float, I64, DoubleI64, DoubleFloat, Void)]
        [InlineData(TargetArchitecture.ARM64, TargetOS.OSX, Float, I64, I64I64, FloatFloatFloat, DoubleDoubleDouble)]
        [InlineData(TargetArchitecture.ARM, TargetOS.Linux, Float, Void, Void, FloatFloatFloat, DoubleDoubleDouble)]
        [InlineData(TargetArchitecture.Wasm32, TargetOS.Wasi, Float, Void, Void, Void, Void)]
        public void ClassifyStructs(TargetArchitecture architecture, TargetOS os, LlvmValueType wrapper,
                                    LlvmValueType pair, LlvmValueType mixed, LlvmValueType floats, LlvmValueType doubles)
        {
            ModuleDesc module = GetTypes(architecture, os);
            Check(module, "FloatWrapper"u8, wrapper);
            Check(module, "IntPair"u8, pair);
            Check(module, "Mixed"u8, mixed);
            Check(module, "FloatTriple"u8, floats);
            Check(module, "DoubleTriple"u8, doubles);
        }

        [Theory]
        [InlineData(TargetArchitecture.X64, TargetOS.Windows, Void, Void, Void, Void)]
        [InlineData(TargetArchitecture.X64, TargetOS.Linux, I32, I32, I64I32, I64I64)]
        [InlineData(TargetArchitecture.ARM64, TargetOS.Linux, I64, I32, I64I64, I64I64)]
        [InlineData(TargetArchitecture.ARM64, TargetOS.OSX, I64, I32, I64I64, I64I64)]
        [InlineData(TargetArchitecture.ARM, TargetOS.Linux, Void, I32, Void, Void)]
        public void ClassifyOddSizes(TargetArchitecture architecture, TargetOS os, LlvmValueType three,
                                      LlvmValueType threeReturn, LlvmValueType eleven, LlvmValueType fourteen)
        {
            ModuleDesc module = GetTypes(architecture, os);
            Check(module, "ByteTriple"u8, three, threeReturn);
            Check(module, "ByteEleven"u8, eleven);
            Check(module, "ByteFourteen"u8, fourteen);
        }

        [Theory]
        // NAOT-LLVM: "__int128" exists on 64-bit targets only.
        [InlineData(TargetArchitecture.X64, TargetOS.Linux, true)]
        [InlineData(TargetArchitecture.X64, TargetOS.Windows, true)]
        [InlineData(TargetArchitecture.ARM64, TargetOS.OSX, true)]
        [InlineData(TargetArchitecture.ARM, TargetOS.Linux, false)]
        [InlineData(TargetArchitecture.X86, TargetOS.Windows, false)]
        public void Int128ByValueIsAnLlvmI128(TargetArchitecture architecture, TargetOS os, bool byValue)
        {
            ModuleDesc module = GetTypes(architecture, os);
            TypeDesc int128 = module.Context.SystemModule.GetType("System"u8, "Int128"u8);
            ILlvmStructClassifier classifier = LlvmStructClassifiers.Create(module.Context.Target, int128ByValue: true);
            // Windows x64 passes "__int128" by reference and returns it in XMM0.
            bool windows = os == TargetOS.Windows;
            LlvmValueType expected = byValue && !windows ? I128 : LlvmNativeAbi.ClassifyStruct(int128, isReturn: false);
            LlvmValueType expectedReturn = byValue ? (windows ? Vector128 : I128) : LlvmNativeAbi.ClassifyStruct(int128, isReturn: true);
            Assert.Equal(expected, classifier.ClassifyNativeStruct(int128, isReturn: false, vectorCall: false));
            Assert.Equal(expectedReturn, classifier.ClassifyNativeStruct(int128, isReturn: true, vectorCall: false));
            Assert.Equal(LlvmNativeAbi.ClassifyStruct(int128, isReturn: false),
                LlvmStructClassifiers.Create(module.Context.Target).ClassifyNativeStruct(int128, isReturn: false, vectorCall: false));

            TypeDesc pair = module.GetType("ILCompiler.Compiler.Tests.Assets.LlvmTypes"u8, "IntPair"u8);
            Assert.Equal(LlvmNativeAbi.ClassifyStruct(pair, isReturn: false), classifier.ClassifyNativeStruct(pair, isReturn: false, vectorCall: false));
        }

        [Theory]
        [InlineData(TargetArchitecture.X64, TargetOS.Linux, "i128", "i32 i128 i128 i128 i128")]
        [InlineData(TargetArchitecture.ARM64, TargetOS.Linux, "i128", "i32 i128 i128 i128 i128")]
        [InlineData(TargetArchitecture.X64, TargetOS.Windows, "<4 x i32>", "i32 ptr ptr ptr ptr")]
        public void Int128ByValueFollowsTheCAbi(TargetArchitecture architecture, TargetOS os, string result, string parameters)
        {
            ModuleDesc module = GetTypes(architecture, os, int128ByValue: true);
            TypeDesc methods = module.GetType("ILCompiler.Compiler.Tests.Assets.LlvmTypes"u8, "NativeMethods"u8);
            LlvmFunctionType type = LlvmAbi.GetFunctionType(null, methods.GetMethod("Wide"u8, null));
            Assert.Equal(result, type.ReturnSignature);
            Assert.Equal(parameters, string.Join(' ', Enumerable.Range(0, type.Parameters.Length).Select(type.ParameterSignature)));
        }

        [Fact]
        public void ArmSoftFloatDoesNotUseHfaRegisters()
        {
            ModuleDesc module = GetTypes(TargetArchitecture.ARM, TargetOS.Linux, TargetAbi.NativeAotArmel);
            Check(module, "FloatWrapper"u8, Void, I32);
            Check(module, "FloatTriple"u8, Void);
        }

        [Fact]
        public void WindowsX86UsesStackArgumentsAndSmallRegisterReturns()
        {
            ModuleDesc module = GetTypes(TargetArchitecture.X86, TargetOS.Windows);
            Check(module, "FloatWrapper"u8, Void, I32);
            Check(module, "IntPair"u8, Void, I64);
            Check(module, "ByteTriple"u8, Void);
        }

        [Theory]
        [InlineData(TargetArchitecture.X86)]
        [InlineData(TargetArchitecture.X64)]
        public void VectorCallUsesHomogeneousRegisters(TargetArchitecture architecture)
        {
            ModuleDesc module = GetTypes(architecture, TargetOS.Windows);
            TypeDesc triple = module.GetType("ILCompiler.Compiler.Tests.Assets.LlvmTypes"u8, "FloatTriple"u8);
            TypeDesc mixed = module.GetType("ILCompiler.Compiler.Tests.Assets.LlvmTypes"u8, "Mixed"u8);
            Assert.Equal(FloatFloatFloat, LlvmNativeAbi.ClassifyStruct(triple, isReturn: false, vectorCall: true));
            Assert.Equal(FloatFloatFloat, LlvmNativeAbi.ClassifyStruct(triple, isReturn: true, vectorCall: true));
            Assert.Equal(Void, LlvmNativeAbi.ClassifyStruct(mixed, isReturn: false, vectorCall: true));
            Assert.Equal(Void, LlvmNativeAbi.ClassifyStruct(triple, isReturn: false));
            Assert.Equal("<{ <4 x i32>, <4 x i32> }>", LlvmAbi.GetTypeName(Vector128x2));
            Assert.Equal("<{ <2 x i32>, <2 x i32>, <2 x i32> }>", LlvmAbi.GetTypeName(Vector64x3));
        }

        [Fact]
        public void WindowsX86DecorationsCountOriginalArguments()
        {
            ModuleDesc module = GetTypes(TargetArchitecture.X86, TargetOS.Windows);
            TypeDesc methods = module.GetType("ILCompiler.Compiler.Tests.Assets.LlvmTypes"u8, "NativeMethods"u8);
            MethodDesc fast = methods.GetMethod("Fast"u8, null);
            MethodDesc std = methods.GetMethod("Std"u8, null);
            Assert.Equal("\u0001@Fast@16", LlvmAbi.GetNativeImportName("Fast", fast, fast.Signature, direct: true));
            Assert.Equal("@Fast@16", LlvmAbi.GetNativeImportName("Fast", fast, fast.Signature, direct: false));
            Assert.Equal("\u0001_Std@16", LlvmAbi.GetNativeImportName("Std", std, std.Signature, direct: true));
            Assert.Equal("Std", LlvmAbi.GetNativeImportName("Std", std, std.Signature, direct: false));
        }

        [Fact]
        public void VarArgsPreserveTheFixedArgumentBoundary()
        {
            var module = (EcmaModule)GetTypes(TargetArchitecture.X64, TargetOS.Windows);
            var reader = module.MetadataReader;
            foreach (var handle in reader.MemberReferences)
            {
                if (!reader.StringComparer.Equals(reader.GetMemberReference(handle).Name, "SumArgs"))
                    continue;

                MethodDesc method = module.GetMethod(handle);
                Assert.True(method.IsPInvoke);
                Assert.Equal(1, method.Signature.LlvmFixedArgumentCount);
                Assert.Equal(4, method.Signature.Length);
                Assert.Equal(TypeFlags.Single, method.Signature[1].Category);
                Assert.Equal(TypeFlags.SByte, method.Signature[2].Category);
                Assert.Equal(TypeFlags.UInt16, method.Signature[3].Category);
                return;
            }
            Assert.Fail("Expected a variable-argument MemberRef.");
        }

        [Theory]
        [InlineData("wii", TargetArchitecture.PowerPC, "powerpc-unknown-unknown-eabi", false)]
        [InlineData("gamecube", TargetArchitecture.PowerPC, "powerpc-unknown-unknown-eabi", false)]
        [InlineData("wiiu", TargetArchitecture.PowerPC, "powerpc-unknown-unknown-eabi", false)]
        [InlineData("psp", TargetArchitecture.Mipsel, "mipsel-unknown-unknown-elf", true)]
        [InlineData("nds", TargetArchitecture.ARM, "armv5te-unknown-none-eabi", true)]
        [InlineData("wince", TargetArchitecture.ARM, "armv4t-unknown-none-eabi", true)]
        [InlineData("horizon", TargetArchitecture.ARM, "armv6k-unknown-none-eabihf", true)]
        [InlineData("vita", TargetArchitecture.ARM, "thumbv7-unknown-none-eabihf", true)]
        public void ConsoleModulesUseTheNativeTriple(string console, TargetArchitecture arch, string triple, bool littleEndian)
        {
            var target = new TargetDetails(arch, TargetOS.Linux, TargetAbi.NativeAot, llvmCodegen: true);
            var config = new LLVMCodegenConfigProvider(target);
            Assert.Equal(4, target.PointerSize);
            Assert.Equal(littleEndian, target.IsLittleEndian);
            Assert.Equal(8, target.GetObjectAlignment(new LayoutInt(8)).AsInt);
            Assert.Equal(".bc", config.ModuleExtension);
            config.SetOptions([new("ObjectWriter", "native"), new("LlvmConsole", console)]);
            Assert.Equal(triple, config.Target);
            Assert.Equal(".o", config.ModuleExtension);
        }

        [Theory]
        [InlineData("LlvmConsole", "wiiu")]
        [InlineData("LlvmConsole", "unknown")]
        [InlineData("ObjectWriter", "native")]
        public void RejectWrongConsoleTarget(string key, string value)
        {
            var config = new LLVMCodegenConfigProvider(new TargetDetails(TargetArchitecture.X64, TargetOS.Linux, TargetAbi.NativeAot, llvmCodegen: true));
            Assert.Throws<System.ArgumentException>(() => config.SetOptions([new(key, value)]));
        }

        [Theory]
        [InlineData(TargetArchitecture.PowerPC, I32, I64)]
        [InlineData(TargetArchitecture.Mipsel, Void, Void)]
        public void ConsoleAggregateArgumentsAndResults(TargetArchitecture arch, LlvmValueType scalar, LlvmValueType pair)
        {
            ModuleDesc module = GetTypes(arch, TargetOS.Linux);
            Check(module, "FloatWrapper"u8, Void, scalar);
            Check(module, "IntPair"u8, Void, pair);
            Check(module, "FloatTriple"u8, Void);
            Check(module, "DoubleTriple"u8, Void);
        }

        [Fact]
        public void PowerPcReturnsSmallAggregatesInOneOrTwoRegisters()
        {
            ModuleDesc module = GetTypes(TargetArchitecture.PowerPC, TargetOS.Linux);
            Check(module, "ByteTriple"u8, Void, I32);
            Check(module, "ByteFive"u8, Void, I64);
            Check(module, "ByteSix"u8, Void, I64);
            Check(module, "ByteSeven"u8, Void, I64);
        }

        // Data layouts that LLVM reports for the triples below.
        private const string ArmebLayout = "E-m:e-p:32:32-Fi8-i64:64-v128:64:128-a:0:32-n32-S64";
        private const string ArmLayout = "e-m:e-p:32:32-Fi8-i64:64-v128:64:128-a:0:32-n32-S64";
        private const string WindowsArmLayout = "e-m:w-p:32:32-Fi8-i64:64-v128:64:128-a:0:32-n32-S64";

        [Theory]
        [InlineData(TargetOS.Linux, TargetAbi.NativeAot, true, "armv7-unknown-linux-gnueabihf")]
        [InlineData(TargetOS.Linux, TargetAbi.NativeAot, false, "armebv7-unknown-linux-gnueabihf")]
        [InlineData(TargetOS.Linux, TargetAbi.NativeAotArmel, false, "armebv7-unknown-linux-gnueabi")]
        [InlineData(TargetOS.Windows, TargetAbi.NativeAot, true, "thumbv7-pc-windows-msvc")]
        public void ArmTriplesFollowTheByteOrder(TargetOS os, TargetAbi abi, bool littleEndian, string triple)
        {
            var target = new TargetDetails(TargetArchitecture.ARM, os, abi, llvmCodegen: true) { IsLittleEndian = littleEndian };
            Assert.Equal(triple, new LLVMCodegenConfigProvider(target).Target);
        }

        [Theory]
        [InlineData(ArmebLayout, true)]
        [InlineData(ArmLayout, false)]
        [InlineData(WindowsArmLayout, false)]
        [InlineData("m:e-E-p:32:32", true)]
        [InlineData("p:32:32", false)]
        public void DataLayoutByteOrder(string layout, bool bigEndian)
        {
            Assert.Equal(bigEndian, LLVMCodegenConfigProvider.IsBigEndianDataLayout(layout));
        }

        [Theory]
        [InlineData(TargetOS.Linux, false, "", ArmebLayout)]
        [InlineData(TargetOS.Linux, true, "", ArmLayout)]
        [InlineData(TargetOS.Windows, true, "", WindowsArmLayout)]
        public void ByteOrderMatchesTheDataLayout(TargetOS os, bool littleEndian, string targetOption, string layout)
        {
            LLVMCodegenConfigProvider config = CreateArmConfig(os, littleEndian, targetOption, out TargetDetails target);
            config.ValidateDataLayout(target, layout);
            Assert.Equal(layout, config.DataLayout);
        }

        [Theory]
        // Windows ARM is little-endian only, so "armeb" gets a little-endian triple.
        [InlineData(TargetOS.Windows, false, "", WindowsArmLayout)]
        // A "Target" option of the other byte order.
        [InlineData(TargetOS.Linux, false, "armv7-unknown-linux-gnueabihf", ArmLayout)]
        [InlineData(TargetOS.Linux, true, "armebv7-unknown-linux-gnueabihf", ArmebLayout)]
        public void ByteOrderMismatchIsRejected(TargetOS os, bool littleEndian, string targetOption, string layout)
        {
            LLVMCodegenConfigProvider config = CreateArmConfig(os, littleEndian, targetOption, out TargetDetails target);
            System.ArgumentException ex = Assert.Throws<System.ArgumentException>(() => config.ValidateDataLayout(target, layout));
            Assert.Contains("byte order", ex.Message);
        }

        private static LLVMCodegenConfigProvider CreateArmConfig(TargetOS os, bool littleEndian, string targetOption, out TargetDetails target)
        {
            target = new TargetDetails(TargetArchitecture.ARM, os, TargetAbi.NativeAot, llvmCodegen: true) { IsLittleEndian = littleEndian };
            var config = new LLVMCodegenConfigProvider(target);
            if (targetOption.Length != 0)
                config.SetOptions([new KeyValuePair<string, string>("Target", targetOption)]);
            return config;
        }

        private static void Check(ModuleDesc module, System.ReadOnlySpan<byte> name, LlvmValueType expected,
                                  LlvmValueType? expectedReturn = null)
        {
            TypeDesc type = module.GetType("ILCompiler.Compiler.Tests.Assets.LlvmTypes"u8, name);
            Assert.Equal(expected, LlvmNativeAbi.ClassifyStruct(type, isReturn: false));
            Assert.Equal(expectedReturn ?? expected, LlvmNativeAbi.ClassifyStruct(type, isReturn: true));
        }

        private static ModuleDesc GetTypes(TargetArchitecture architecture, TargetOS os, TargetAbi abi = TargetAbi.NativeAot,
                                           bool int128ByValue = false)
        {
            var target = new TargetDetails(architecture, os, abi, llvmCodegen: true);
            var context = new CompilerTypeSystemContext(target, SharedGenericsMode.CanonicalReferenceTypes, DelegateFeature.All);
            context.InputFilePaths = new Dictionary<string, string>
            {
                { "Test.CoreLib", "Test.CoreLib.dll" },
                { "ILCompiler.Compiler.Tests.Assets", "ILCompiler.Compiler.Tests.Assets.dll" }
            };
            context.ReferenceFilePaths = new Dictionary<string, string>();
            context.SetSystemModule(context.GetModuleForSimpleName("Test.CoreLib"));
            context.LlvmStructClassifier = LlvmStructClassifiers.Create(target, int128ByValue);
            return context.GetModuleForSimpleName("ILCompiler.Compiler.Tests.Assets");
        }
    }
}
