// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using ILCompiler.Wit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

#nullable enable

namespace ILCompiler.WitGenerator
{
    /// <summary>
    /// Generates C# bindings for the WIT worlds of a project. Its input is the "*.wit" files and the "*.witbindings" file with
    /// the worlds, which the build passes for WasmWitBindings items.
    /// </summary>
    [Generator(LanguageNames.CSharp)]
    public sealed class WitBindingsGenerator : IIncrementalGenerator
    {
        internal const string FilesStep = "WitFiles";
        internal const string ImplementationsStep = "WitImplementations";
        internal const string OutputStep = "WitOutput";

        private const string ExportAttribute = "System.Runtime.InteropServices.Wasi.WitExportAttribute";

        private static readonly DiagnosticDescriptor s_syntaxError = new DiagnosticDescriptor(
            "WIT0001", "Error in a WIT file", "{0}", "Wit", DiagnosticSeverity.Error, isEnabledByDefault: true);
        private static readonly DiagnosticDescriptor s_notSupported = new DiagnosticDescriptor(
            "WIT0002", "WIT function is not supported", "The function '{0}' is left out: maps, lists with a fixed length and error contexts are not supported", "Wit", DiagnosticSeverity.Warning, isEnabledByDefault: true);
        private static readonly DiagnosticDescriptor s_notImplemented = new DiagnosticDescriptor(
            "WIT0003", "WIT export is not implemented", "The world '{0}' exports '{1}': implement '{2}' in a class with the attribute [WitExport]", "Wit", DiagnosticSeverity.Error, isEnabledByDefault: true);
        private static readonly DiagnosticDescriptor s_implementedTwice = new DiagnosticDescriptor(
            "WIT0004", "WIT export has more than one implementation", "'{0}' has more than one class with the attribute [WitExport]: {1}", "Wit", DiagnosticSeverity.Error, isEnabledByDefault: true);
        private static readonly DiagnosticDescriptor s_conflict = new DiagnosticDescriptor(
            "WIT0005", "WIT interface has two definitions", "Two of the WasmWitBindings items have a different '{0}'. Set the metadata Namespace of one of them.", "Wit", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor s_needsPreview3 = new DiagnosticDescriptor(
            "WIT0006", "WIT function needs WASI preview 3", "The function '{0}' is async or has a stream or future, which only WASI preview 3 has: set the property WasiVersion to p3", "Wit", DiagnosticSeverity.Error, isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor s_unfinishedResult = new DiagnosticDescriptor(
            "WIT0007", "WIT export returns a stream without being async", "The export '{0}' returns a stream or future, but is not an async func: what is not written when it returns is only written while an async export of the component runs", "Wit", DiagnosticSeverity.Warning, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            IncrementalValueProvider<ImmutableArray<(string Path, string Text)>> files = context.AdditionalTextsProvider
                .Where(static file => file.Path.EndsWith(".wit", StringComparison.OrdinalIgnoreCase) || file.Path.EndsWith(WitWorldReference.FileExtension, StringComparison.OrdinalIgnoreCase))
                .Select(static (file, cancellationToken) => (file.Path, file.GetText(cancellationToken)?.ToString() ?? ""))
                .WithTrackingName(FilesStep)
                .Collect();
            IncrementalValueProvider<ImmutableArray<(string Class, string Base)>> implementations = context.SyntaxProvider
                .ForAttributeWithMetadataName(ExportAttribute, static (node, _) => node is ClassDeclarationSyntax, GetBaseTypes)
                .SelectMany(static (types, _) => types)
                .WithTrackingName(ImplementationsStep)
                .Collect();
            IncrementalValuesProvider<Output> output = files.Combine(implementations)
                .SelectMany(static (input, cancellationToken) => Generate(input.Left, input.Right, cancellationToken))
                .WithTrackingName(OutputStep);
            context.RegisterSourceOutput(output, static (context, output) => output.Report(context));
        }

        // The base types of a class, as they are written: the generated interfaces are not part of the compilation yet.
        private static ImmutableArray<(string, string)> GetBaseTypes(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
        {
            string name = context.TargetSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return context.TargetSymbol.DeclaringSyntaxReferences
                .SelectMany(reference => ((TypeDeclarationSyntax)reference.GetSyntax(cancellationToken)).BaseList?.Types ?? default)
                .Select(type => (name, type.Type.ToString().Replace("global::", "").Replace(" ", "")))
                .ToImmutableArray();
        }

        /// <summary>A generated file or a diagnostic. Equal ones cause no new output.</summary>
        internal readonly struct Output : IEquatable<Output>
        {
            private readonly DiagnosticDescriptor? _descriptor;
            private readonly string _arguments;
            private readonly string _path;
            private readonly TextSpan _span;
            private readonly LinePositionSpan _lines;

            public Output(string name, string text)
            {
                Name = name;
                Text = text;
                _arguments = "";
                _path = "";
            }

            public Output(DiagnosticDescriptor descriptor, WitSpan span, params string[] arguments)
            {
                Name = "";
                Text = "";
                _descriptor = descriptor;
                _arguments = string.Join("\n", arguments);
                _path = span.Source.Path;
                _span = new TextSpan(span.Start, span.Length);
                (int Line, int Column) start = span.Source.GetPosition(span.Start);
                (int Line, int Column) end = span.Source.GetPosition(span.Start + span.Length);
                _lines = new LinePositionSpan(new LinePosition(start.Line, start.Column), new LinePosition(end.Line, end.Column));
            }

            public string Name { get; }
            public string Text { get; }

            public void Report(SourceProductionContext context)
            {
                if (_descriptor is null)
                {
                    context.AddSource(Name, Text);
                }
                else
                {
                    context.ReportDiagnostic(Diagnostic.Create(_descriptor, Location.Create(_path, _span, _lines), _arguments.Split('\n')));
                }
            }

            public bool Equals(Output other) => Name == other.Name && Text == other.Text && _descriptor == other._descriptor
                && _arguments == other._arguments && _path == other._path && _span == other._span && _lines == other._lines;
            public override bool Equals(object? obj) => obj is Output other && Equals(other);
            public override int GetHashCode() => (Name, Text, _arguments, _path, _span).GetHashCode();
        }

        private static ImmutableArray<Output> Generate(ImmutableArray<(string Path, string Text)> files, ImmutableArray<(string Class, string Base)> implementations, CancellationToken cancellationToken)
        {
            ImmutableArray<Output>.Builder outputs = ImmutableArray.CreateBuilder<Output>();
            WitSource[] sources = files.Where(file => file.Path.EndsWith(".wit", StringComparison.OrdinalIgnoreCase)).Select(file => new WitSource(file.Path, file.Text)).ToArray();
            List<(WitWorldReference Reference, WitResolvedWorld World)> worlds = new List<(WitWorldReference, WitResolvedWorld)>();
            foreach ((string path, string text) in files)
            {
                if (!path.EndsWith(WitWorldReference.FileExtension, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (WitWorldReference reference in WitWorldReference.Parse(text))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        worlds.Add((reference, WitResolver.Resolve(reference.Path, sources.Where(source => WitResolver.IsSourceOf(reference.Path, source.Path)), reference.World, reference.Features)));
                    }
                    catch (WitSyntaxException exception)
                    {
                        outputs.Add(new Output(s_syntaxError, exception.Span, exception.Message));
                    }
                }
            }

            // The namespace of a package has its version only when the project has more than one of them.
            Dictionary<string, HashSet<string>> versions = new Dictionary<string, HashSet<string>>();
            string GetPackageNamespace(WitWorldReference reference, WitPackage package) =>
                (reference.Namespace.Length == 0 ? "" : reference.Namespace + ".") + NameScope.ToNamespace(package.Name);
            foreach ((WitWorldReference reference, WitResolvedWorld world) in worlds)
            {
                foreach (WitPackage package in world.Interfaces.Select(item => item.Package).Append(world.World.Package))
                {
                    string name = GetPackageNamespace(reference, package);
                    if (!versions.TryGetValue(name, out HashSet<string>? used))
                    {
                        versions.Add(name, used = new HashSet<string>());
                    }
                    used.Add(package.Id);
                }
            }

            Dictionary<string, string> definitions = new Dictionary<string, string>();
            HashSet<string> exports = new HashSet<string>();
            List<(Container Container, WorldContext Context, WitWorldReference Reference)> containers = new List<(Container, WorldContext, WitWorldReference)>();
            foreach ((WitWorldReference reference, WitResolvedWorld world) in worlds)
            {
                WorldContext worldContext = new WorldContext(world, package =>
                {
                    string name = GetPackageNamespace(reference, package);
                    return versions[name].Count > 1 && package.Version is not null
                        ? name + ".V" + new string(package.Version.Text.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray())
                        : name;
                });
                foreach (Container container in worldContext.Containers)
                {
                    worldContext.Emitters.Add(new ContainerEmitter(worldContext, container, reference.IsPublic));
                    if (container.Types.Count == 0 && container.Functions.Count == 0)
                    {
                        continue;
                    }
                    // Worlds can share an interface.
                    string definition = container.Source is WitInterface item ? WitWriter.Write(item) : WitWriter.Write(world);
                    if (!definitions.TryGetValue(container.QualifiedName, out string? other))
                    {
                        definitions.Add(container.QualifiedName, definition);
                        containers.Add((container, worldContext, reference));
                    }
                    else if (other != definition)
                    {
                        outputs.Add(new Output(s_conflict, container.Source.Span, container.Source is WitInterface conflict ? conflict.Id : container.Source.Name));
                    }
                }
            }

            foreach ((Container container, WorldContext worldContext, WitWorldReference reference) in containers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (WitFunction function in ContainerEmitter.GetUnsupportedFunctions(container))
                {
                    outputs.Add(new Output(s_notSupported, function.Span, function.Name));
                }

                if (!reference.HasAsync)
                {
                    WitFunction[] asyncFunctions = ContainerEmitter.GetAsyncFunctions(container).ToArray();
                    foreach (WitFunction function in asyncFunctions)
                    {
                        outputs.Add(new Output(s_needsPreview3, function.Span, function.Name));
                    }
                    if (asyncFunctions.Length != 0)
                    {
                        continue;
                    }
                }

                foreach (WitFunction function in ContainerEmitter.GetFunctionsWithUnfinishedResults(container))
                {
                    outputs.Add(new Output(s_unfinishedResult, function.Span, function.Name));
                }

                string? implementation = null;
                if (container.IsExport && (container.Functions.Count != 0 || container.Types.Any(type => type.Kind == WitDefinitionKind.Resource)))
                {
                    string[] classes = implementations
                        .Where(item => container.QualifiedName == item.Base || container.QualifiedName.EndsWith("." + item.Base, StringComparison.Ordinal))
                        .Select(item => item.Class).Distinct().ToArray();
                    implementation = classes.FirstOrDefault();
                    if (classes.Length == 0)
                    {
                        outputs.Add(new Output(s_notImplemented, container.Source.Span, worldContext.World.World.Name,
                            container.Source is WitInterface item ? item.Id : string.Join(", ", container.Functions.Select(function => function.Name)), container.QualifiedName));
                    }
                    else if (classes.Length > 1)
                    {
                        outputs.Add(new Output(s_implementedTwice, container.Source.Span, container.QualifiedName, string.Join(", ", classes)));
                    }
                }
                outputs.Add(new Output(container.QualifiedName + ".g.cs", worldContext.Emitters.Find(emitter => emitter.Container == container)!.Emit(implementation)));
            }
            return outputs.ToImmutable();
        }
    }
}
