// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ILCompiler.WitGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace ILCompiler.Wit.Tests
{
    internal sealed class TextFile : AdditionalText
    {
        private readonly SourceText _text;

        public TextFile(string path, string text)
        {
            Path = path;
            _text = SourceText.From(text, Encoding.UTF8);
        }

        public override string Path { get; }
        public override SourceText GetText(CancellationToken cancellationToken = default) => _text;
    }

    /// <summary>Runs the generator on WIT files and compiles its output.</summary>
    internal static class GeneratorHost
    {
        private static readonly CSharpParseOptions s_parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        private static readonly ImmutableArray<MetadataReference> s_references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Where(path => Path.GetFileName(path) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name == "netstandard.dll" || name == "mscorlib.dll"))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToImmutableArray();
        private static readonly SyntaxTree[] s_runtime = Directory.GetFiles(GetDataPath("runtime"), "*.cs").Select(path => Parse(File.ReadAllText(path))).ToArray();

        public static string GetDataPath(string name) => Path.Combine(AppContext.BaseDirectory, name);

        public static SyntaxTree Parse(string text) => CSharpSyntaxTree.ParseText(text, s_parseOptions);

        public static CSharpCompilation CreateCompilation(string source) => CSharpCompilation.Create("Test",
            s_runtime.Append(Parse(source)), s_references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));

        public static GeneratorDriver CreateDriver(IEnumerable<AdditionalText> files) => CSharpGeneratorDriver.Create(
            new[] { new WitBindingsGenerator().AsSourceGenerator() }, files, s_parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

        /// <summary>Runs the generator, and returns its files and diagnostics. The application has to compile.</summary>
        public static GeneratorRunResult Run(IEnumerable<AdditionalText> files, string source = "", bool compiles = true)
        {
            GeneratorDriver driver = CreateDriver(files).RunGeneratorsAndUpdateCompilation(CreateCompilation(source), out Compilation compilation, out _);
            GeneratorRunResult result = driver.GetRunResult().Results.Single();
            Assert.Null(result.Exception);
            if (compiles)
            {
                using MemoryStream image = new MemoryStream();
                string[] errors = compilation.Emit(image).Diagnostics
                    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                    .Select(diagnostic => $"{diagnostic}: {diagnostic.Location.SourceTree?.GetText().Lines[diagnostic.Location.GetLineSpan().StartLinePosition.Line]}").ToArray();
                Assert.True(errors.Length == 0, string.Join("\n", errors.Take(20)));
            }
            return result;
        }

        /// <summary>Runs the generator on one WIT file.</summary>
        public static GeneratorRunResult Run(string wit, string source = "", bool compiles = true, string world = "", string version = "p3") =>
            Run(CreateFiles(wit, world, version), source, compiles);

        public static AdditionalText[] CreateFiles(string wit, string world = "", string version = "p3") => new AdditionalText[]
        {
            new TextFile("/app/world.wit", wit),
            new TextFile("/app/obj/app.witbindings", $"/app/world.wit\t{world}\t\t\t\t{version}"),
        };

        public static WitSource[] ReadSources(string directory) => Directory.GetFiles(directory, "*.wit", SearchOption.AllDirectories)
            .Select(path => new WitSource(path, File.ReadAllText(path))).ToArray();
    }
}
