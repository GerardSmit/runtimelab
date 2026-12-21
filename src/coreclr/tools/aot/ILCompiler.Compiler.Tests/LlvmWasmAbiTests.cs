// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using ILCompiler.DependencyAnalysis.Llvm;
using ILCompiler.DependencyAnalysis.Wasm;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using Xunit;

namespace ILCompiler.Compiler.Tests
{
    // NAOT-LLVM: golden WebAssembly signatures. ILC uses LlvmMethodAbi for the signatures of the functions it
    // references, and the JIT classifies structs through the same GetPrimitiveTypeForTrivialWasmStruct. Any change to
    // these expectations is an ABI change: the managed one must stay consistent between ILC and the JIT, and the
    // native one must match the C ABI of other WebAssembly compilers.
    public class LlvmWasmAbiTests
    {
        private const string Namespace = "ILCompiler.Compiler.Tests.Assets.LlvmWasmAbi";

        [Theory]
        // Managed signatures: the shadow stack comes first, then 'this', the return buffer and the generic context.
        [InlineData("Void", "i32 -> ")]
        [InlineData("Primitives", "i32 i32 i32 i32 i32 i32 i32 i32 i32 -> i32")]
        [InlineData("Wide", "i32 i64 i64 f32 f64 i32 i32 -> i64")]
        [InlineData("References", "i32 i32 i32 i32 i32 -> i32")]
        [InlineData("Enums", "i32 i32 i64 -> i32")]
        [InlineData("Wrappers", "i32 i32 i32 i32 i32 i64 f32 f64 i32 i32 i64 -> i32")]
        [InlineData("Nested", "i32 f32 i64 -> f32")]
        [InlineData("Pair", "i32 i32 i32 i32 i32 i32 -> ")]
        [InlineData("Packed", "i32 i32 i32 i32 -> i32")]
        [InlineData("Wide128", "i32 i32 i32 i32 -> ")]
        [InlineData("Vector", "i32 i64 -> i64")]
        [InlineData("Instance", "i32 i32 i32 -> i32")]
        [InlineData("InstanceWrapper", "i32 i32 f32 -> f32")]
        [InlineData("InstanceByRefReturn", "i32 i32 i32 -> ")]
        public void ManagedSignaturesWasm32(string method, string expected)
        {
            Assert.Equal(expected, GetSignature(TargetArchitecture.Wasm32, method, native: false));
        }

        [Theory]
        [InlineData("References", "i64 i64 i64 i64 i64 -> i64")]
        [InlineData("Wrappers", "i64 i32 i32 i32 i32 i64 f32 f64 i64 i64 i64 -> i32")]
        [InlineData("Pair", "i64 i64 i64 i64 i64 i64 -> ")]
        [InlineData("Wide128", "i64 i64 i64 i64 -> ")]
        [InlineData("Instance", "i64 i64 i32 -> i32")]
        public void ManagedSignaturesWasm64(string method, string expected)
        {
            Assert.Equal(expected, GetSignature(TargetArchitecture.Wasm64, method, native: false));
        }

        [Theory]
        // Native signatures (P/Invoke and UnmanagedCallersOnly) have no shadow stack.
        [InlineData("NativePair", "i32 i32 i32 f32 -> ")]
        [InlineData("NativeWide", "i32 i32 i32 f64 -> ")]
        [InlineData("Exported", "i32 i32 i32 -> i64")]
        [InlineData("Primitives", "i32 i32 i32 i32 i32 i32 i32 i32 -> i32")]
        public void NativeSignaturesWasm32(string method, string expected)
        {
            Assert.Equal(expected, GetSignature(TargetArchitecture.Wasm32, method, native: true));
        }

        [Theory]
        // With "LlvmInt128ByValue", Int128 is an LLVM i128 in the native ABI, as clang passes "__int128": two i64
        // parameters, or a hidden result pointer. The managed ABI does not change.
        [InlineData("NativeWide", true, "i32 i64 i64 i32 f64 -> ")]
        [InlineData("Exported", true, "i32 i64 i64 i32 -> i64")]
        [InlineData("NativePair", true, "i32 i32 i32 f32 -> ")]
        [InlineData("Wide128", false, "i32 i32 i32 i32 -> ")]
        public void Int128ByValueWasm32(string method, bool native, string expected)
        {
            Assert.Equal(expected, GetSignature(TargetArchitecture.Wasm32, method, native, int128ByValue: true));
        }

        [Fact]
        public void SharedGenericMethodTakesTheGenericContext()
        {
            TypeSystemContext context = GetModule(TargetArchitecture.Wasm32).Context;
            var generic = (MetadataType)GetModule(TargetArchitecture.Wasm32).GetType(U8(Namespace), U8("Generic`1"));
            MethodDesc method = generic.MakeInstantiatedType(context.CanonType).GetMethod(U8("Shared"), null);
            Assert.Equal("i32 i32 i32 -> i32", Format(LlvmMethodAbi.GetFunctionSignature(method)));
        }

        [Theory]
        // The struct classification that the JIT also uses (getPrimitiveTypeForLlvmStruct).
        [InlineData("BoolWrapper", TypeFlags.Boolean)]
        [InlineData("ByteWrapper", TypeFlags.Byte)]
        [InlineData("ShortWrapper", TypeFlags.Int16)]
        [InlineData("CharWrapper", TypeFlags.Char)]
        [InlineData("IntWrapper", TypeFlags.Int32)]
        [InlineData("LongWrapper", TypeFlags.Int64)]
        [InlineData("FloatWrapper", TypeFlags.Single)]
        [InlineData("DoubleWrapper", TypeFlags.Double)]
        [InlineData("PointerWrapper", TypeFlags.IntPtr)]
        [InlineData("ObjectWrapper", TypeFlags.Class)]
        [InlineData("EnumWrapper", TypeFlags.Int64)]
        [InlineData("NestedFloat", TypeFlags.Single)]
        [InlineData("DeepNestedLong", TypeFlags.Int64)]
        [InlineData("PackedInt", TypeFlags.Int32)]
        [InlineData("Empty", null)]
        [InlineData("IntPair", null)]
        [InlineData("ByteTriple", null)]
        [InlineData("FloatPair", null)]
        [InlineData("PackedByteInt", null)]
        [InlineData("PaddedInt", null)]
        public void ClassifyStructs(string name, TypeFlags? expected)
        {
            TypeDesc type = GetModule(TargetArchitecture.Wasm32).GetType(U8(Namespace), U8(name));
            // The JIT sees an enum as its underlying type.
            Assert.Equal(expected, LlvmMethodAbi.GetPrimitiveTypeForTrivialWasmStruct(type)?.UnderlyingType.Category);
        }

        [Fact]
        public void ClassifyIntrinsicStructs()
        {
            ModuleDesc module = GetModule(TargetArchitecture.Wasm32);
            TypeSystemContext context = module.Context;
            TypeDesc single = context.GetWellKnownType(WellKnownType.Single);
            ModuleDesc system = context.SystemModule;
            TypeDesc int128 = system.GetType(U8("System"), U8("Int128"));
            TypeDesc vector64 = ((MetadataType)system.GetType(U8("System.Runtime.Intrinsics"), U8("Vector64`1"))).MakeInstantiatedType(single);
            TypeDesc vector128 = ((MetadataType)system.GetType(U8("System.Runtime.Intrinsics"), U8("Vector128`1"))).MakeInstantiatedType(single);

            Assert.Equal(16, int128.GetElementSize().AsInt);
            Assert.Null(LlvmMethodAbi.GetPrimitiveTypeForTrivialWasmStruct(int128));
            Assert.Equal(TypeFlags.UInt64, LlvmMethodAbi.GetPrimitiveTypeForTrivialWasmStruct(vector64)?.Category);
            Assert.Null(LlvmMethodAbi.GetPrimitiveTypeForTrivialWasmStruct(vector128));
        }

        [Fact]
        public void ParameterLimit()
        {
            string fits = GetSignature(TargetArchitecture.Wasm32, "FitsParameterLimit", native: false);
            Assert.Equal(1000, fits.Split(" -> ")[0].Split(' ').Length);

            // The parameters from the last fitting one on go in a block, which the last parameter points to.
            string[] folded = GetSignature(TargetArchitecture.Wasm32, "ExceedsParameterLimit", native: false).Split(" -> ")[0].Split(' ');
            Assert.Equal(1000, folded.Length);
            Assert.All(folded, t => Assert.Equal("i32", t));
            string[] folded64 = GetSignature(TargetArchitecture.Wasm64, "ExceedsParameterLimit", native: false).Split(" -> ")[0].Split(' ');
            Assert.Equal(1000, folded64.Length);
            Assert.Equal("i64", folded64[999]);

            // A native signature has no place for a block, and fails the compilation with the name of the method.
            NotSupportedException e = Assert.Throws<NotSupportedException>(
                () => GetSignature(TargetArchitecture.Wasm32, "ExceedsNativeParameterLimit", native: true));
            Assert.Contains("ExceedsNativeParameterLimit", e.Message);
        }

        private static string GetSignature(TargetArchitecture architecture, string name, bool native, bool int128ByValue = false)
        {
            var methods = (MetadataType)GetModule(architecture, int128ByValue).GetType(U8(Namespace), U8("Methods"));
            MethodDesc method = methods.GetMethod(U8(name), null);
            return Format(LlvmMethodAbi.GetFunctionSignature(method, native ? LlvmFunctionAbiOptions.IsNative : 0));
        }

        private static byte[] U8(string value) => System.Text.Encoding.UTF8.GetBytes(value);

        private static string Format(LlvmFunctionSignature type) =>
            string.Join(" ", type.Parameters.ToArray().Select(t => t.ToTypeString())) + " -> " +
            string.Join(" ", type.Results.ToArray().Select(t => t.ToTypeString()));

        private static ModuleDesc GetModule(TargetArchitecture architecture, bool int128ByValue = false)
        {
            var target = new TargetDetails(architecture, TargetOS.Wasi, TargetAbi.NativeAot, llvmCodegen: true);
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
