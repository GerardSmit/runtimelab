// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.Interop.UnitTests;
using Xunit;

namespace JSImportGenerator.Unit.Tests
{
    // NAOT-LLVM: the names of the WASM exports of the [JSExport] wrappers. The JS host computes the same names
    // ("fixupSymbolName" in "nativeaot.ts"), so these vectors have to stay in sync with that function.
    public class ExportNameTests
    {
        private static string FixupSymbolName(string name)
        {
            MethodInfo method = typeof(Microsoft.Interop.JavaScript.JSExportGenerator)
                .GetMethod("FixupSymbolName", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            return (string)method.Invoke(null, [name])!;
        }

        [Theory]
        [InlineData("Abc09", "Abc09")]
        [InlineData("_", "__")]
        [InlineData("A.B", "A_2E_B")]
        [InlineData("A_B", "A__B")]
        [InlineData("a-b", "a_2D_b")]
        [InlineData("a+b", "a_2B_b")]
        [InlineData("[My-Assembly]N.C/D:M_12", "_5B_My_2D_Assembly_5D_N_2E_C_2F_D_3A_M__12")]
        [InlineData("\u00E9", "_C3__A9_")]                         // Latin, two UTF-8 bytes
        [InlineData("\u0416", "_D0__96_")]                         // Cyrillic, two UTF-8 bytes
        [InlineData("\u6F22", "_E6__BC__A2_")]                     // CJK, three UTF-8 bytes
        [InlineData("\U0001D49C", "_F0__9D__92__9C_")]             // Supplementary plane, a surrogate pair in UTF-16
        public void FixupSymbolName_Vectors(string name, string expected)
        {
            Assert.Equal(expected, FixupSymbolName(name));
        }

        [Fact]
        public void FixupSymbolName_IsInjective()
        {
            string[] names = ["A.B", "A_B", "A_.B", "A._B", "A__B", "A_2E_B", "A-B", "A+B", "A\u00E9", "A_C3__A9_", "A_5F_B"];
            Assert.Equal(names.Length, names.Select(FixupSymbolName).Distinct().Count());
        }

        private static List<string> GetEntryPointNames(string source, string methodName)
        {
            Compilation comp = TestUtils.CreateCompilation(source, allowUnsafe: true);
            TestUtils.AssertPreSourceGeneratorCompilation(comp);
            Compilation newComp = TestUtils.RunGenerators(comp, out var generatorDiags, new Microsoft.Interop.JavaScript.JSExportGenerator());
            Assert.Empty(generatorDiags);
            TestUtils.AssertPostSourceGeneratorCompilation(newComp);

            List<string> names = new();
            foreach (SyntaxTree tree in newComp.SyntaxTrees)
            {
                foreach (Match m in Regex.Matches(tree.ToString(), "EntryPoint\\s*=\\s*\"([^\"]+)\""))
                {
                    if (m.Groups[1].Value.Contains(methodName))
                    {
                        names.Add(m.Groups[1].Value);
                    }
                }
            }

            return names;
        }

        [Fact]
        public void DistinctExportsDoNotShareASymbol()
        {
            // The same signature in two types, whose names only differ in "." and "_".
            string source = """
                using System.Runtime.InteropServices.JavaScript;
                namespace A
                {
                    public partial class B_C { [JSExport] public static int Value() => 1; }
                }
                namespace A.B
                {
                    public partial class C { [JSExport] public static int Value() => 2; }
                }
                """;

            List<string> names = GetEntryPointNames(source, "Value");
            Assert.Equal(2, names.Count);
            Assert.Equal(2, names.Distinct().Count());
        }

        [Fact]
        public void CollidingOverloadsAreReported()
        {
            // Two overloads whose parameter types have the same hash, so the same export name. Without the check,
            // LLVM would rename one of the functions and JS would call the other one with the wrong arguments.
            string source = """
                using System.Runtime.InteropServices.JavaScript;
                public partial class C
                {
                    [JSExport] public static void M(char a, double[] b, double? c, int d) { }
                    [JSExport] public static void M(double a, double[] b, double[] c, double[] d) { }
                    [JSExport] public static void M(string a) { }
                }
                """;

            Compilation comp = TestUtils.CreateCompilation(source, allowUnsafe: true);
            TestUtils.RunGenerators(comp, out var generatorDiags, new Microsoft.Interop.JavaScript.JSExportGenerator());

            Diagnostic[] collisions = generatorDiags.Where(d => d.Id == "SYSLIB1088").ToArray();
            Assert.Equal(2, collisions.Length);
            Assert.All(collisions, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
            Assert.Equal(2, collisions.Select(d => d.Location.GetLineSpan().StartLinePosition.Line).Distinct().Count());
        }

        [Fact]
        public void NonAsciiExportsHaveTheUtf8Name()
        {
            // Latin and non-Latin letters. C# has no identifiers in the supplementary planes, so those are in the vectors only.
            string source =
                "using System.Runtime.InteropServices.JavaScript;\n" +
                "namespace \u00DCn\u00EF { public partial class \u0108lass { [JSExport] public static int \u0416\u00E9llo() => 1; } }\n";

            List<string> names = GetEntryPointNames(source, "llo_");
            string prefix = FixupSymbolName("[compilation]\u00DCn\u00EF.\u0108lass:\u0416\u00E9llo_");
            Assert.Contains(names, n => n.StartsWith(prefix, StringComparison.Ordinal));
        }
    }
}
