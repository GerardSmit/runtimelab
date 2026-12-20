// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;
using ILCompiler.DependencyAnalysis;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using Xunit;

namespace ILCompiler.Compiler.Tests
{
    // The data that ILC lays out for a big-endian target ("armeb"), next to the little-endian layout it keeps for
    // every other target.
    public class BigEndianTests
    {
        private const string AssetsNamespace = "ILCompiler.Compiler.Tests.Assets";

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ObjectDataBuilderWritesTheByteOrderOfTheTarget(bool littleEndian)
        {
            var builder = new ObjectDataBuilder(CreateTarget(littleEndian), relocsOnly: false);
            builder.EmitShort(0x0102);
            builder.EmitUShort(0x0304);
            builder.EmitInt(0x05060708);
            builder.EmitUInt(0x090A0B0C);
            builder.EmitLong(0x1112131415161718);
            ObjectDataBuilder.Reservation shortReservation = builder.ReserveShort();
            ObjectDataBuilder.Reservation intReservation = builder.ReserveInt();
            ObjectDataBuilder.Reservation uintReservation = builder.ReserveInt();
            builder.EmitShort(shortReservation, 0x2122);
            builder.EmitInt(intReservation, 0x23242526);
            builder.EmitUInt(uintReservation, 0x2728292A);
            // The NativeFormat streams are little-endian on every target.
            builder.EmitCompressedUInt(0x31323334);
            builder.EmitLittleEndianUInt(0x35363738);

            byte[] expected =
            [
                .. Order(littleEndian, 0x01, 0x02),
                .. Order(littleEndian, 0x03, 0x04),
                .. Order(littleEndian, 0x05, 0x06, 0x07, 0x08),
                .. Order(littleEndian, 0x09, 0x0A, 0x0B, 0x0C),
                .. Order(littleEndian, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18),
                .. Order(littleEndian, 0x21, 0x22),
                .. Order(littleEndian, 0x23, 0x24, 0x25, 0x26),
                .. Order(littleEndian, 0x27, 0x28, 0x29, 0x2A),
                15, 0x34, 0x33, 0x32, 0x31,
                0x38, 0x37, 0x36, 0x35,
            ];
            Assert.Equal(expected, builder.ToObjectData().Data);
        }

        [Theory]
        [InlineData("Shorts", 2)]
        [InlineData("Ints", 4)]
        [InlineData("Longs", 8)]
        public void BigEndianTargetsGetSwappedFieldRvaData(string arrayName, int elementSize)
        {
            NodeFactory factory = CreateNodeFactory(littleEndian: false);
            EcmaField field = GetArrayRvaField(factory.TypeSystemContext, arrayName, elementSize);
            byte[] original = field.GetFieldRvaData();

            var node = Assert.IsType<SwappedFieldRvaDataNode>(factory.FieldRvaData(field, elementSize));
            Assert.Same(node, factory.FieldRvaData(field, elementSize));
            Assert.Equal(elementSize, node.ElementSize);

            byte[] swapped = node.GetData(factory).Data;
            Assert.Equal(original.Length, swapped.Length);
            for (int i = 0; i < original.Length; i += elementSize)
            {
                for (int j = 0; j < elementSize; j++)
                    Assert.Equal(original[i + j], swapped[i + elementSize - 1 - j]);
            }

            // The IL data itself is unchanged, and the plain node still has it.
            Assert.Equal(original, field.GetFieldRvaData());
            Assert.Equal(original, ((ObjectNode)factory.FieldRvaData(field)).GetData(factory).Data);
            Assert.NotEqual(node.GetMangledName(factory.NameMangler), ((ISymbolNode)factory.FieldRvaData(field)).GetMangledName(factory.NameMangler));

            // Bytes have no order.
            Assert.IsType<FieldRvaDataNode>(factory.FieldRvaData(field, 1));
        }

        [Theory]
        [InlineData("Shorts", 2)]
        [InlineData("Ints", 4)]
        [InlineData("Longs", 8)]
        public void LittleEndianTargetsKeepTheOriginalFieldRvaData(string arrayName, int elementSize)
        {
            NodeFactory factory = CreateNodeFactory(littleEndian: true);
            EcmaField field = GetArrayRvaField(factory.TypeSystemContext, arrayName, elementSize);
            Assert.Same(factory.FieldRvaData(field), factory.FieldRvaData(field, elementSize));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PreinitializedArraysUseTheByteOrderOfTheTarget(bool littleEndian)
        {
            (MetadataType type, TypePreinit.PreinitializationInfo info) = Scan(littleEndian, "BigEndianPreinitArray"u8);

            // An element of an array initialized from RVA data, and arithmetic on another one.
            Assert.Equal(Order(littleEndian, 0x01, 0x02, 0x03, 0x04), GetRawData(info, type, "FirstInt"));
            Assert.Equal(Order(littleEndian, 0x05, 0x06, 0x07, 0x09), GetRawData(info, type, "SecondIntPlusOne"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PreinitializedNumbersUseTheByteOrderOfTheTarget(bool littleEndian)
        {
            (MetadataType type, TypePreinit.PreinitializationInfo info) = Scan(littleEndian, "BigEndianPreinitScalars"u8);

            Assert.Equal(Order(littleEndian, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08), GetRawData(info, type, "Long"));
            Assert.Equal(Order(littleEndian, 0x05, 0x06, 0x07, 0x09), GetRawData(info, type, "Int"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PreinitializedStringsUseTheByteOrderOfTheTarget(bool littleEndian)
        {
            (MetadataType type, TypePreinit.PreinitializationInfo info) = Scan(littleEndian, "BigEndianPreinitString"u8);

            Assert.Equal(Order(littleEndian, 0x00, 0x00, 0x00, 0x02), GetRawData(info, type, "TextLength"));

            // The string classes are private: read the string and its bytes through reflection.
            object text = info.GetFieldValue(type.GetField("Text"u8));
#pragma warning disable IL2075
            Assert.Equal("AB", text.GetType().GetProperty("ValueAsString", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(text));
            byte[] textBytes = (byte[])text.GetType().GetField("_value", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(text);
#pragma warning restore IL2075
            int firstChar = type.Context.Target.PointerSize + sizeof(int);
            Assert.Equal([.. Order(littleEndian, 0x00, 0x41), .. Order(littleEndian, 0x00, 0x42)], textBytes[firstChar..(firstChar + 4)]);
        }

        [Fact]
        public void PreinitializationDoesNotLeakTheByteOrder()
        {
            Scan(littleEndian: false, "BigEndianPreinitScalars"u8);
            (MetadataType type, TypePreinit.PreinitializationInfo info) = Scan(littleEndian: true, "BigEndianPreinitScalars"u8);
            Assert.Equal(new byte[] { 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01 }, GetRawData(info, type, "Long"));
        }

        private static byte[] Order(bool littleEndian, params byte[] bigEndianBytes)
        {
            if (littleEndian)
                Array.Reverse(bigEndianBytes);
            return bigEndianBytes;
        }

        private static TargetDetails CreateTarget(bool littleEndian) =>
            new TargetDetails(TargetArchitecture.ARM, TargetOS.Linux, TargetAbi.NativeAot, llvmCodegen: true) { IsLittleEndian = littleEndian };

        private static CompilerTypeSystemContext CreateContext(bool littleEndian)
        {
            var context = new CompilerTypeSystemContext(CreateTarget(littleEndian), SharedGenericsMode.CanonicalReferenceTypes, DelegateFeature.All);
            context.InputFilePaths = new Dictionary<string, string>
            {
                { "Test.CoreLib", "Test.CoreLib.dll" },
                { AssetsNamespace, AssetsNamespace + ".dll" }
            };
            context.ReferenceFilePaths = new Dictionary<string, string>();
            context.SetSystemModule(context.GetModuleForSimpleName("Test.CoreLib"));
            return context;
        }

        private static EcmaModule GetAssetsModule(CompilerTypeSystemContext context) =>
            (EcmaModule)context.GetModuleForSimpleName(AssetsNamespace);

        private static NodeFactory CreateNodeFactory(bool littleEndian)
        {
            CompilerTypeSystemContext context = CreateContext(littleEndian);
            var group = new SingleFileCompilationModuleGroup();
            var preinitManager = new PreinitializationManager(context, group, new NativeAotILProvider(),
                new TypePreinit.DisabledPreinitializationPolicy(), new StaticReadOnlyFieldPolicy(), null);
            return new ILScanNodeFactory(context, group, new AnalysisBasedMetadataManager(context), new EmptyInteropStubManager(),
                new NativeAotNameMangler(new UnixNodeMangler()), preinitManager, new UsageBasedTypeMapManager(TypeMapMetadata.Empty));
        }

        // The RVA field that holds the initial data of an array of BigEndianData.
        private static EcmaField GetArrayRvaField(TypeSystemContext context, string arrayName, int elementSize)
        {
            var module = GetAssetsModule((CompilerTypeSystemContext)context);
            MetadataType type = module.GetType("ILCompiler.Compiler.Tests.Assets"u8, "BigEndianData"u8);
            int length = arrayName switch { "Shorts" => 5, "Ints" => 6, "Longs" => 7, _ => throw new ArgumentException(arrayName) };

            EcmaField result = null;
            foreach (MetadataType candidate in module.GetAllTypes())
            {
                foreach (FieldDesc field in candidate.GetFields())
                {
                    if (field is EcmaField ecmaField && ecmaField.HasRva && ecmaField.GetFieldRvaData().Length == length * elementSize)
                    {
                        Assert.Null(result);
                        result = ecmaField;
                    }
                }
            }
            Assert.NotNull(result);
            Assert.NotNull(type.GetField(System.Text.Encoding.UTF8.GetBytes(arrayName)));
            return result;
        }

        private static (MetadataType, TypePreinit.PreinitializationInfo) Scan(bool littleEndian, ReadOnlySpan<byte> typeName)
        {
            MetadataType type = GetAssetsModule(CreateContext(littleEndian)).GetType("ILCompiler.Compiler.Tests.Assets"u8, typeName);
            var ilProvider = new NativeAotILProvider();
            var flowAnnotations = new ILLink.Shared.TrimAnalysis.FlowAnnotations(Logger.Null, ilProvider,
                new Dataflow.CompilerGeneratedState(ilProvider, Logger.Null, disableGeneratedCodeHeuristics: true));
            TypePreinit.PreinitializationInfo info = TypePreinit.ScanType(new SingleFileCompilationModuleGroup(), ilProvider,
                new AllowAllPolicy(), new StaticReadOnlyFieldPolicy(), flowAnnotations, type);
            Assert.True(info.IsPreinitialized, info.FailureReason);
            return (type, info);
        }

        private static byte[] GetRawData(TypePreinit.PreinitializationInfo info, MetadataType type, string fieldName)
        {
            TypePreinit.ISerializableValue value = info.GetFieldValue(type.GetField(System.Text.Encoding.UTF8.GetBytes(fieldName)));
            Assert.True(value.GetRawData(null, out object data));
            return (byte[])data;
        }

        private sealed class AllowAllPolicy : TypePreinit.TypePreinitializationPolicy
        {
            public override bool CanPreinitialize(DefType type) => true;
            public override bool CanPreinitializeAllConcreteFormsForCanonForm(DefType type) => false;
        }
    }
}
