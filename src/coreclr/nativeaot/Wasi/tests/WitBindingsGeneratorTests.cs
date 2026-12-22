// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ILCompiler.WitGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ILCompiler.Wit.Tests
{
    public class WitBindingsGeneratorTests
    {
        private const string Usings = "using System; using System.Runtime.InteropServices.Wasi;\n";

        [Theory]
        [InlineData("0.2.8")]
        [InlineData("0.3.0")]
        public void CompilesWasi(string version)
        {
            string root = GeneratorHost.GetDataPath("wasi/" + version);
            // The exports are "run" and the handler of HTTP requests, which are async in 0.3.0.
            string source = version == "0.3.0" ? "[WitExport] class Command : Wasi.Cli.IRun { } [WitExport] class Handler : Wasi.Http.IHandler { }" : """
                [WitExport] class Command : Wasi.Cli.IRun { public static void Run() { } }
                [WitExport] class Handler : Wasi.Http.IIncomingHandler
                {
                    public static void Handle(Wasi.Http.Types.IncomingRequest request, Wasi.Http.Types.ResponseOutparam responseOut) =>
                        Wasi.Http.Types.ResponseOutparam.Set(responseOut, WitResult<Wasi.Http.Types.OutgoingResponse, Wasi.Http.Types.ErrorCode>.Err(Wasi.Http.Types.ErrorCode.InternalError("no")));
                }
                """;
            IEnumerable<AdditionalText> files = GeneratorHost.ReadSources(root).Select(file => new TextFile(file.Path, file.Text))
                .Append(new TextFile("/app/app.witbindings", $"{root}\tall\t\t\t"));
            GeneratorRunResult result = GeneratorHost.Run(files, Usings + source);
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Equal(version == "0.3.0", result.Diagnostics.Any(diagnostic => diagnostic.Id == "WIT0002"));
        }

        [Fact]
        public void CompilesTheExampleOfTheDocumentation()
        {
            string text = File.ReadAllText(GeneratorHost.GetDataPath("docs/interop.md")).ReplaceLineEndings("\n");
            string GetBlock(string language)
            {
                int section = text.IndexOf("### The source generator", StringComparison.Ordinal);
                int start = text.IndexOf($"```{language}\n", section, StringComparison.Ordinal) + language.Length + 4;
                return text.Substring(start, text.IndexOf("```", start, StringComparison.Ordinal) - start);
            }
            Assert.Empty(GeneratorHost.Run(GetBlock("wit"), GetBlock("csharp")).Diagnostics);
        }

        [Fact]
        public void MatchesTheSnapshot()
        {
            string wit = File.ReadAllText(GeneratorHost.GetDataPath("smoke/world.wit"));
            string source = File.ReadAllText(GeneratorHost.GetDataPath("smoke/WitBindings.cs"));
            GeneratorRunResult result = GeneratorHost.Run(wit, source);
            Assert.Empty(result.Diagnostics);
            string actual = string.Join("\n", result.GeneratedSources.OrderBy(file => file.HintName, StringComparer.Ordinal).Select(file => $"// {file.HintName}\n{file.SourceText}"));
            string path = GeneratorHost.GetDataPath("snapshots/WitBindings.txt");
            // Set the variable to the file in the repository to write it again.
            if (Environment.GetEnvironmentVariable("WIT_SNAPSHOT") is string target)
            {
                File.WriteAllText(target, actual);
                path = target;
            }
            Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));
        }

        [Fact]
        public void UnchangedFilesCauseNoOutput()
        {
            string wit = File.ReadAllText(GeneratorHost.GetDataPath("smoke/world.wit"));
            string source = File.ReadAllText(GeneratorHost.GetDataPath("smoke/WitBindings.cs"));
            AdditionalText[] files = GeneratorHost.CreateFiles(wit);
            CSharpCompilation compilation = GeneratorHost.CreateCompilation(source);
            GeneratorDriver driver = GeneratorHost.CreateDriver(files).RunGenerators(compilation);

            // Code of the application changes, and a WIT file is saved again.
            AdditionalText saved = new TextFile(files[0].Path, wit);
            driver = driver.ReplaceAdditionalText(files[0], saved).RunGenerators(compilation.AddSyntaxTrees(GeneratorHost.Parse("class Other { }")));
            Assert.All(GetReasons(driver), reason => Assert.True(reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, reason.ToString()));

            // A comment changes nothing in the files either.
            driver = driver.ReplaceAdditionalText(saved, new TextFile(files[0].Path, wit + "\n// The end."));
            driver = driver.RunGenerators(compilation);
            Assert.All(GetReasons(driver), reason => Assert.True(reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, reason.ToString()));

            static IEnumerable<IncrementalStepRunReason> GetReasons(GeneratorDriver driver) =>
                driver.GetRunResult().Results.Single().TrackedSteps[WitBindingsGenerator.OutputStep].SelectMany(step => step.Outputs).Select(output => output.Reason);
        }

        [Fact]
        public void ReportsErrorsWithTheirLine()
        {
            Diagnostic diagnostic = Assert.Single(GeneratorHost.Run("package a:b;\nworld w { import x; }").Diagnostics);
            Assert.Equal("WIT0001", diagnostic.Id);
            FileLinePositionSpan span = diagnostic.Location.GetLineSpan();
            Assert.Equal(("/app/world.wit", 1, 17), (span.Path, span.StartLinePosition.Line, span.StartLinePosition.Character));
        }

        [Fact]
        public void ReportsMissingImplementations()
        {
            const string Wit = "package a:b; interface i { f: func(); } world w { export i; export g: func(); }";
            GeneratorRunResult result = GeneratorHost.Run(Wit);
            Assert.Equal(new[] { "WIT0003", "WIT0003" }, result.Diagnostics.Select(diagnostic => diagnostic.Id));
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.GetMessage().Contains("'A.B.II'"));

            result = GeneratorHost.Run(Wit, Usings + """
                [WitExport] class First : A.B.II, A.B.IW { public static void F() { } public static void G() { } }
                """);
            Assert.Empty(result.Diagnostics);

            result = GeneratorHost.Run(Wit, Usings + """
                using A.B;
                [WitExport] class First : II, IW { public static void F() { } public static void G() { } }
                [WitExport] class Second : II { public static void F() { } }
                """);
            Assert.Equal("WIT0004", Assert.Single(result.Diagnostics).Id);
        }

        [Fact]
        public void LeavesOutAsyncFunctions()
        {
            GeneratorRunResult result = GeneratorHost.Run("package a:b; interface i { f: async func(); g: func(s: stream<u8>); h: func(); } world w { import i; }",
                "class C { void M() => A.B.I.H(); }");
            Assert.Equal(new[] { "WIT0002", "WIT0002" }, result.Diagnostics.Select(diagnostic => diagnostic.Id));
        }

        [Fact]
        public void SharesTheInterfacesOfWorlds()
        {
            const string First = "package a:first; world w { import c:d/i; } package c:d { interface i { f: func(); } }";
            const string Second = "package a:second; world w { import c:d/i; } package c:d { interface i { f: func(); } }";
            GeneratorRunResult Run(string second, string metadata) => GeneratorHost.Run(new AdditionalText[]
            {
                new TextFile("/app/1.wit", First),
                new TextFile("/app/2.wit", second),
                new TextFile("/app/app.witbindings", $"/app/1.wit\n/app/2.wit\t\t\t{metadata}\t"),
            });
            Assert.Equal(new[] { "C.D.I.g.cs" }, Run(Second, "").GeneratedSources.Select(source => source.HintName));
            string other = Second.Replace("f: func()", "f: func(x: u8)");
            Assert.Equal("WIT0005", Assert.Single(Run(other, "").Diagnostics).Id);
            Assert.Equal(new[] { "C.D.I.g.cs", "Other.C.D.I.g.cs" }, Run(other, "Other").GeneratedSources.Select(source => source.HintName));
        }

        [Fact]
        public void NamesPackagesWithTwoVersions()
        {
            GeneratorRunResult result = GeneratorHost.Run("""
                package a:b;
                world w { import c:d/i@1.0.0; import c:d/i@2.0.0-rc.1; }
                package c:d@1.0.0 { interface i { f: func(); } }
                package c:d@2.0.0-rc.1 { interface i { f: func(); } }
                """, "class Application { void M() { C.D.V1_0_0.I.F(); C.D.V2_0_0_rc_1.I.F(); } }");
            Assert.Empty(result.Diagnostics);
        }

        // Names that C# does not allow, or that the base classes have.
        [Fact]
        public void MakesNamesUnique()
        {
            GeneratorRunResult result = GeneratorHost.Run("""
                package a:b;
                interface poll {
                  resource poll { constructor(handle: u32); poll: func(); dispose: func(); get-type: func(); handle: static func(); }
                  record tag { tag: u32, equals: u32 }
                  variant case { case(u32), tag, equals, none }
                  enum e { e, to-string }
                  poll-all: func(%class: u32, scope: u32, value: string);
                }
                world w { import poll; export poll; }
                """, Usings + """
                using A.B;
                class C { void M() { using var p = new Poll.PollResource(1u); p.Poll(); Poll.PollAll(@class: 1, @scope: 2, @value: ""); } }
                [WitExport] class Implementation : IPoll
                {
                    class Resource : IPoll.Poll { public override void Invoke() { } public override void Dispose2() { } public override void GetType2() { } }
                    public static IPoll.Poll CreatePoll(uint handle) => new Resource();
                    public static void PollHandle() { }
                    public static void PollAll(uint a, uint b, string c) { }
                }
                """);
            Assert.Empty(result.Diagnostics);
        }

        // All types, as parameters and results, in values and in memory.
        [Fact]
        public void CompilesAllTypes()
        {
            string[] types = { "bool", "s8", "u8", "s16", "u16", "s32", "u32", "s64", "u64", "f32", "f64", "char", "string",
                "e", "f", "big", "rec", "v", "r", "borrow<r>", "tuple<u8>", "tuple<u8, string, s64>" };
            List<string> functions = new List<string>();
            foreach (string type in types)
            {
                string[] forms = { type, $"list<{type}>", $"option<{type}>", $"option<option<{type}>>", $"list<option<list<{type}>>>", $"result<{type}, {type}>", $"list<result<_, {type}>>", $"tuple<{type}, result<{type}>>" };
                foreach (string form in forms)
                {
                    string result = type == "borrow<r>" ? "" : $" -> {form}";
                    functions.Add($"f{functions.Count}: func(x: {form}, y: {form}){result};");
                }
            }
            string wit = $$"""
                package a:b;
                interface i {
                  enum e { a, b }
                  flags f { a, b }
                  flags big { {{string.Join(", ", Enumerable.Range(0, 32).Select(i => $"f{i}"))}} }
                  record rec { a: u8, b: string, c: option<list<u16>>, d: v }
                  variant v { a, b(u32), c(f32), d(f64), e(string), f(list<tuple<char, bool>>) }
                  resource r { constructor(v: v) -> result<r, v>; m: func(a: rec, b: rec, c: rec) -> result<tuple<r, u8>, e>; }
                  {{string.Join("\n", functions)}}
                }
                world w { import i; }
                world x { export i; }
                """;
            Assert.Empty(GeneratorHost.Run(wit, metadata: "w").Diagnostics);

            // The abstract class only needs the members when it is not abstract, so this takes them from the interface.
            GeneratorRunResult exported = GeneratorHost.Run(wit, metadata: "x");
            string implementation = Usings + "[WitExport] class Implementation : A.B.II {" + string.Concat(
                CSharpSyntaxTree.ParseText(exported.GeneratedSources.Single().SourceText).GetRoot().DescendantNodes()
                    .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
                    .Where(method => method.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.AbstractKeyword)) && method.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.StaticKeyword)))
                    .Select(method => "public static " + method.ReturnType + " " + method.Identifier + method.ParameterList + " => throw null!;\n")) + "}";
            Assert.Empty(GeneratorHost.Run(wit, implementation, metadata: "x").Diagnostics);
        }

        [Theory]
        [InlineData("tuple<u8, u64, u8>", 24, 8, "ili")]
        [InlineData("option<u8>", 2, 1, "ii")]
        [InlineData("option<f32>", 8, 4, "if")]
        [InlineData("result<f32, u32>", 8, 4, "ii")]
        [InlineData("result<f32, u64>", 16, 8, "il")]
        [InlineData("result<f64, u64>", 16, 8, "il")]
        [InlineData("result<string, f64>", 16, 8, "ili")]
        [InlineData("result", 1, 1, "i")]
        [InlineData("list<u64>", 8, 4, "ii")]
        public void HasTheCanonicalLayout(string type, int size, int alignment, string flat)
        {
            WitResolvedWorld world = WitResolver.Resolve("/w.wit", new[] { new WitSource("/w.wit", $"package a:b; world w {{ import f: func(x: {type}); }}") }, null, Array.Empty<string>());
            AbiType abi = AbiType.Create(world.ImportedFunctions[0].Parameters[0].Type!);
            Assert.Equal((size, alignment, flat), (abi.Size, abi.Alignment, abi.Flat));
        }
    }
}
