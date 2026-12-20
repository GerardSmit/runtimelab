// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Build.Tasks;
using Xunit;

namespace ILCompiler.Compiler.Tests
{
    // NAOT-LLVM: The "RelocateMstat" task patches the code sizes of the methods that are only known after linking into the
    // "Methods" method of an MSTAT report. These tests build small reports like the ones the MSTAT dumper writes.
    public class MstatRelocatorTests
    {
        private const string LinkMapHeader = "    Addr      Off     Size Out     In      Symbol";

        private readonly record struct Relocation(string Name, int IlOffset);

        private sealed class Report
        {
            public byte[] Image;
            public List<Relocation> Relocations;
        }

        [Fact]
        public void OneMethodReportUsesTinyHeader()
        {
            Report report = BuildReport(["Foo"]);
            Assert.Equal(0x2, report.Image[GetMethodsBodyFileOffset(report.Image)] & 0x3);

            string[] warnings = Relocate(report, new Dictionary<string, int> { ["Foo"] = 0x1234 }, out byte[] result);

            Assert.Empty(warnings);
            Assert.Equal([0x1234], ReadSizes(result, report.Relocations));
            AssertOnlyPatched(report, result);
        }

        [Fact]
        public void FullReportUsesFatHeader()
        {
            string[] names = Enumerable.Range(0, 40).Select(i => $"Method{i}").ToArray();
            Report report = BuildReport(names);
            Assert.Equal(0x3, report.Image[GetMethodsBodyFileOffset(report.Image)] & 0x3);

            Dictionary<string, int> linkMap = new();
            for (int i = 0; i < names.Length; i++)
            {
                if (i != 7) // One method has no code in the link map.
                    linkMap[names[i]] = 100 + i * 3;
            }

            string[] warnings = Relocate(report, linkMap, out byte[] result);

            Assert.Empty(warnings);
            int[] expected = names.Select((_, i) => i != 7 ? 100 + i * 3 : 0).ToArray();
            Assert.Equal(expected, ReadSizes(result, report.Relocations));
            AssertOnlyPatched(report, result);
        }

        [Fact]
        public void FullReportRelocatesFromLinkMapWithBlankAndShortRows()
        {
            string[] names = Enumerable.Range(0, 30).Select(i => $"M{i}").ToArray();
            Report report = BuildReport(names);

            string linkMapText = string.Join("\n",
                LinkMapHeader,
                "",
                "       0        0       30 TYPE",
                "      30       30       10 IMPORT",
                "",
                "      40       40     2000 CODE",
                "",
                "      41       41        7         a.o:(M0)",
                "      48",
                "      48       48",
                "      48       48        a",
                "",
                "      50       50       20         a.o:(M1)",
                "      70       70        3         a.o:(M1)",
                "     100      100     fff0         b.o:(M2)",
                "      80       80        4         b.o:(not_a_function)",
                "      84       84       zz         b.o:(M3)",
                "",
                "    3000     3000      100 DATA",
                "    3000     3000       10         a.o:(M4)");
            Dictionary<string, int> linkMap = MstatRelocator.ParseLinkMap(new StringReader(linkMapText));

            Assert.Equal(
                new Dictionary<string, int> { ["M0"] = 7, ["M1"] = 0x23, ["M2"] = 0xfff0, ["not_a_function"] = 4 },
                linkMap);

            string[] warnings = Relocate(report, linkMap, out byte[] result);

            Assert.Empty(warnings);
            int[] expected = names.Select(n => linkMap.GetValueOrDefault(n)).ToArray();
            Assert.Equal(expected, ReadSizes(result, report.Relocations));
            AssertOnlyPatched(report, result);
        }

        [Fact]
        public void LinkMapWithOnlyShortRowsIsEmpty()
        {
            Assert.Empty(MstatRelocator.ParseLinkMap(new StringReader("")));
            Assert.Empty(MstatRelocator.ParseLinkMap(new StringReader("\n\n 1 2\n 1 2 3\n")));
            Assert.Empty(MstatRelocator.ParseLinkMap(new StringReader("  1 2 3 CODE\n\n  4\n  4 5\n  4 5 6\n")));
        }

        [Fact]
        public void InvalidRelocationsAreSkipped()
        {
            Report report = BuildReport(["A", "B", "C", "D"], extraRelocations:
            [
                new Relocation("A", 100000),  // Past the end of the method body.
                new Relocation("B", -4),      // Before the method body.
                new Relocation("C", -1),
                new Relocation("D", 0x7fffffff),
                new Relocation("A", 22),      // The immediate would end one byte after the body (25 bytes).
            ]);

            Dictionary<string, int> linkMap = new() { ["A"] = 1, ["B"] = 2, ["C"] = 3, ["D"] = 4 };
            string[] warnings = Relocate(report, linkMap, out byte[] result);

            Assert.Equal(5, warnings.Length);
            Assert.All(warnings, w => Assert.Contains("outside the method body", w));

            // The valid relocations were applied and nothing else changed.
            List<Relocation> valid = report.Relocations.Take(4).ToList();
            Assert.Equal([1, 2, 3, 4], ReadSizes(result, valid));
            AssertOnlyPatched(report, result, valid);
        }

        [Fact]
        public void RelocationsOutsideTheFileAreSkipped()
        {
            string[] names = Enumerable.Range(0, 40).Select(i => $"Method{i}").ToArray();
            Report report = BuildReport(names, extraRelocations: [new Relocation("Method0", 0x10000000)]);

            // The header claims a huge method, so only the check of the file offset catches the relocation.
            byte[] image = (byte[])report.Image.Clone();
            int bodyStart = GetMethodsBodyFileOffset(image);
            Assert.Equal(0x3, image[bodyStart] & 0x3);
            BitConverter.GetBytes(0x7ffff000).CopyTo(image, bodyStart + 4);
            report = new Report { Image = image, Relocations = report.Relocations };

            string[] warnings = Relocate(report, names.ToDictionary(n => n, _ => 77), out byte[] result);

            string warning = Assert.Single(warnings);
            Assert.Contains("outside the file", warning);
            List<Relocation> valid = report.Relocations.Take(names.Length).ToList();
            // The header is fat, and System.Reflection.Metadata rejects its fake size, so read the file.
            int ilStart = GetMethodsBodyFileOffset(result) + 12;
            Assert.All(valid, r => Assert.Equal(77, BitConverter.ToInt32(result, ilStart + r.IlOffset)));
            AssertOnlyPatched(report, result, valid);
        }

        [Fact]
        public void BadNameOffsetsAreSkipped()
        {
            Report report = BuildReport(["A"], rawRelocations: [(0, int.MaxValue), (0, -1)]);

            string[] warnings = Relocate(report, new Dictionary<string, int> { ["A"] = 5 }, out byte[] result);

            Assert.Equal(2, warnings.Length);
            Assert.All(warnings, w => Assert.Contains("name offset", w));
            Assert.Equal([5], ReadSizes(result, report.Relocations));
        }

        [Fact]
        public void TruncatedRelocationTableIsDiagnosed()
        {
            Report report = BuildReport(["A"], trailingRelocationBytes: 3);

            string[] warnings = Relocate(report, new Dictionary<string, int> { ["A"] = 9 }, out byte[] result);

            Assert.Single(warnings);
            Assert.Contains("truncated", warnings[0]);
            Assert.Equal([9], ReadSizes(result, report.Relocations));
        }

        [Fact]
        public void UnsupportedHeaderFormatIsRejected()
        {
            Report report = BuildReport(["A"]);
            byte[] image = (byte[])report.Image.Clone();
            image[GetMethodsBodyFileOffset(image)] = 0x04; // Low two bits are 0b00, which is neither tiny nor fat.

            using MemoryStream stream = new(image);
            bool success = MstatRelocator.TryRelocate(stream, new Dictionary<string, int> { ["A"] = 1 }, _ => { }, out string error);

            Assert.False(success);
            Assert.Contains("neither tiny nor fat", error);

            // Nothing was written.
            byte[] expected = (byte[])report.Image.Clone();
            expected[GetMethodsBodyFileOffset(expected)] = 0x04;
            Assert.Equal(expected, image);
        }

        [Fact]
        public void ReportWithoutMethodsMethodIsLeftAlone()
        {
            MetadataBuilder metadata = new();
            metadata.AddModule(0, metadata.GetOrAddString("empty"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("empty"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            BlobBuilder image = new();
            new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);
            byte[] bytes = image.ToArray();

            using MemoryStream stream = new((byte[])bytes.Clone());
            List<string> warnings = new();
            Assert.True(MstatRelocator.TryRelocate(stream, new Dictionary<string, int>(), warnings.Add, out string error));
            Assert.Null(error);
            Assert.Empty(warnings);
            Assert.Equal(bytes, stream.ToArray());
        }

        [Fact]
        public void IlHeadersAreDecoded()
        {
            // Tiny: the size is in the upper six bits.
            Assert.True(MstatRelocator.TryDecodeIlHeader([(byte)((13 << 2) | 0x2), 0, 0], out int headerSize, out int codeSize, out _));
            Assert.Equal((1, 13), (headerSize, codeSize));
            Assert.True(MstatRelocator.TryDecodeIlHeader([0x02], out headerSize, out codeSize, out _));
            Assert.Equal((1, 0), (headerSize, codeSize));

            // Fat: the size of the header in DWORDs is the top nibble of the flags word, the code size is at offset 4.
            byte[] fat = [0x13, 0x30, 0x08, 0x00, 0x2c, 0x01, 0x00, 0x00, 0x11, 0x00, 0x00, 0x11];
            Assert.True(MstatRelocator.TryDecodeIlHeader(fat, out headerSize, out codeSize, out _));
            Assert.Equal((12, 300), (headerSize, codeSize));

            // Fat header with extra DWORDs.
            byte[] bigFat = [0x1b, 0x50, 0x08, 0x00, 0x10, 0x00, 0x00, 0x00, 0x11, 0x00, 0x00, 0x11, 0, 0, 0, 0, 0, 0, 0, 0];
            Assert.True(MstatRelocator.TryDecodeIlHeader(bigFat, out headerSize, out codeSize, out _));
            Assert.Equal((20, 16), (headerSize, codeSize));

            Assert.False(MstatRelocator.TryDecodeIlHeader([], out _, out _, out string error));
            Assert.Contains("empty", error);
            Assert.False(MstatRelocator.TryDecodeIlHeader([0x00, 0x00], out _, out _, out error));
            Assert.Contains("neither tiny nor fat", error);
            Assert.False(MstatRelocator.TryDecodeIlHeader([0x01, 0x00], out _, out _, out error));
            Assert.Contains("neither tiny nor fat", error);
            Assert.False(MstatRelocator.TryDecodeIlHeader([0x13, 0x30, 0x08], out _, out _, out error));
            Assert.Contains("truncated", error);
            Assert.False(MstatRelocator.TryDecodeIlHeader([0x13, 0x10, 0x08, 0x00, 0x2c, 0x01, 0x00, 0x00, 0x11, 0x00, 0x00, 0x11], out _, out _, out error));
            Assert.Contains("header size", error);
            Assert.False(MstatRelocator.TryDecodeIlHeader([0x13, 0x30, 0x08, 0x00, 0xff, 0xff, 0xff, 0xff, 0x11, 0x00, 0x00, 0x11], out _, out _, out error));
            Assert.Contains("code size", error);
        }

        private static string[] Relocate(Report report, IReadOnlyDictionary<string, int> linkMap, out byte[] result)
        {
            List<string> warnings = new();
            using MemoryStream stream = new((byte[])report.Image.Clone());
            Assert.True(MstatRelocator.TryRelocate(stream, linkMap, warnings.Add, out string error), error);
            result = stream.ToArray();
            return warnings.ToArray();
        }

        // Builds a report with a "Methods" method that has one "ldc.i4 <size>" per name, relocated like the MSTAT dumper does.
        private static Report BuildReport(
            string[] names,
            Relocation[] extraRelocations = null,
            (int IlOffset, int NameOffset)[] rawRelocations = null,
            int trailingRelocationBytes = 0)
        {
            BlobBuilder mangledNames = new();
            BlobBuilder relocs = new();
            InstructionEncoder il = new(new BlobBuilder());
            List<Relocation> relocations = new();
            Dictionary<string, int> nameOffsets = new();

            foreach (string name in names)
            {
                il.OpCode(ILOpCode.Ldc_i4);
                int sizeOffset = il.Offset;
                il.Token(0);
                il.OpCode(ILOpCode.Pop);

                int nameOffset = mangledNames.Count;
                nameOffsets.Add(name, nameOffset);
                mangledNames.WriteSerializedString(name);

                relocs.WriteInt32(sizeOffset);
                relocs.WriteInt32(nameOffset);
                relocations.Add(new Relocation(name, sizeOffset));
            }
            il.OpCode(ILOpCode.Ret);

            foreach (Relocation extra in extraRelocations ?? [])
            {
                // The extra relocations name a symbol that was added before.
                relocs.WriteInt32(extra.IlOffset);
                relocs.WriteInt32(nameOffsets[extra.Name]);
                relocations.Add(extra);
            }
            foreach ((int ilOffset, int nameOffset) in rawRelocations ?? [])
            {
                relocs.WriteInt32(ilOffset);
                relocs.WriteInt32(nameOffset);
            }
            for (int i = 0; i < trailingRelocationBytes; i++)
            {
                relocs.WriteByte(0);
            }

            MetadataBuilder metadata = new();
            metadata.AddModule(0, metadata.GetOrAddString("report"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("report"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
            metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            BlobBuilder signature = new();
            new BlobEncoder(signature).MethodSignature().Parameters(0, returnType => returnType.Void(), parameters => { });

            BlobBuilder ilStream = new();
            ilStream.WriteInt32(0); // Method bodies start at a non-zero offset.
            MethodBodyStreamEncoder bodies = new(ilStream);
            int bodyOffset = bodies.AddMethodBody(il, maxStack: 8);
            metadata.AddMethodDefinition(
                MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString("Methods"), metadata.GetOrAddBlob(signature), bodyOffset, default);

            List<(string Name, BlobBuilder Content)> sections = [(".szreloc", relocs), (".names", mangledNames)];
            ManagedPEBuilder builder = new CustomSectionsPEBuilder(metadata, ilStream, sections);
            BlobBuilder image = new();
            builder.Serialize(image);

            return new Report { Image = image.ToArray(), Relocations = relocations };
        }

        private static int GetMethodsBodyFileOffset(byte[] image)
        {
            using PEReader reader = new(ImmutableArray.Create(image));
            MetadataReader md = reader.GetMetadataReader();
            int rva = md.MethodDefinitions.Select(h => md.GetMethodDefinition(h)).Single(m => md.GetString(m.Name) == "Methods").RelativeVirtualAddress;
            SectionHeader section = reader.PEHeaders.SectionHeaders[reader.PEHeaders.GetContainingSectionIndex(rva)];
            return rva - section.VirtualAddress + section.PointerToRawData;
        }

        // Reads the immediates of the relocations with the IL decoder of System.Reflection.Metadata.
        private static int[] ReadSizes(byte[] image, IReadOnlyList<Relocation> relocations)
        {
            using PEReader reader = new(ImmutableArray.Create(image));
            MetadataReader md = reader.GetMetadataReader();
            int rva = md.MethodDefinitions.Select(h => md.GetMethodDefinition(h)).Single(m => md.GetString(m.Name) == "Methods").RelativeVirtualAddress;
            byte[] il = reader.GetMethodBody(rva).GetILBytes();
            return relocations.Select(r => BitConverter.ToInt32(il, r.IlOffset)).ToArray();
        }

        // Asserts that the relocated image only differs from the original one in the immediates of the relocations.
        private static void AssertOnlyPatched(Report report, byte[] result, IEnumerable<Relocation> patched = null)
        {
            Assert.Equal(report.Image.Length, result.Length);

            int bodyStart = GetMethodsBodyFileOffset(report.Image);
            int headerSize = (report.Image[bodyStart] & 0x3) == 0x2 ? 1 : 12;
            HashSet<int> allowed = new();
            foreach (Relocation r in patched ?? report.Relocations)
            {
                for (int i = 0; i < 4; i++)
                    allowed.Add(bodyStart + headerSize + r.IlOffset + i);
            }

            for (int i = 0; i < result.Length; i++)
            {
                if (result[i] != report.Image[i])
                    Assert.Contains(i, allowed);
            }
        }

        private sealed class CustomSectionsPEBuilder : ManagedPEBuilder
        {
            private readonly List<(string Name, BlobBuilder Content)> _sections;

            public CustomSectionsPEBuilder(MetadataBuilder metadata, BlobBuilder ilStream, List<(string, BlobBuilder)> sections)
                : base(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), ilStream, deterministicIdProvider: _ => new BlobContentId(Guid.Empty, 1))
            {
                _sections = sections;
            }

            protected override ImmutableArray<Section> CreateSections()
                => base.CreateSections().AddRange(_sections.Select(s => new Section(s.Name, SectionCharacteristics.MemRead)));

            protected override BlobBuilder SerializeSection(string name, SectionLocation location)
                => _sections.Where(s => s.Name == name).Select(s => s.Content).FirstOrDefault() ?? base.SerializeSection(name, location);
        }
    }
}
