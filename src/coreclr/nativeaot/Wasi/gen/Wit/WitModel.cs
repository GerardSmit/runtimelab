// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;

#nullable enable

namespace ILCompiler.Wit
{
    /// <summary>A place in a WIT file.</summary>
    internal readonly struct WitSpan
    {
        public WitSpan(WitSource source, int start, int length)
        {
            Source = source;
            Start = start;
            Length = length;
        }

        public WitSource Source { get; }
        public int Start { get; }
        public int Length { get; }
    }

    /// <summary>The text of a WIT file.</summary>
    internal sealed class WitSource
    {
        public WitSource(string path, string text)
        {
            Path = path;
            Text = text;
        }

        public string Path { get; }
        public string Text { get; }

        /// <summary>Returns the line and the column of a position, both from zero.</summary>
        public (int Line, int Column) GetPosition(int position)
        {
            int line = 0;
            int lineStart = 0;
            for (int i = 0; i < position && i < Text.Length; i++)
            {
                if (Text[i] == '\n')
                {
                    line++;
                    lineStart = i + 1;
                }
            }
            return (line, position - lineStart);
        }
    }

    /// <summary>An error in a WIT file.</summary>
    internal sealed class WitSyntaxException : Exception
    {
        public WitSyntaxException(string message, WitSpan span) : base(message) => Span = span;

        public WitSpan Span { get; }
    }

    internal enum WitTypeKind
    {
        Bool,
        S8,
        U8,
        S16,
        U16,
        S32,
        U32,
        S64,
        U64,
        F32,
        F64,
        Char,
        String,
        List,
        FixedList,
        Map,
        Option,
        Result,
        Tuple,
        Own,
        Borrow,
        Stream,
        Future,
        ErrorContext,
        /// <summary>A type definition; a resource without "own" or "borrow" is an owned handle.</summary>
        Named,
    }

    internal sealed class WitType
    {
        public WitType(WitTypeKind kind, WitSpan span, params WitType?[] arguments)
        {
            Kind = kind;
            Span = span;
            Arguments = arguments;
        }

        public WitTypeKind Kind { get; }
        public WitSpan Span { get; }

        /// <summary>The arguments. The ones of a result, a stream and a future can be null.</summary>
        public WitType?[] Arguments { get; }

        /// <summary>The length of a fixed-length list.</summary>
        public uint Length { get; set; }

        /// <summary>The name of a type definition.</summary>
        public string? Name { get; set; }

        /// <summary>The type definition, once the names are resolved.</summary>
        public WitTypeDefinition? Definition { get; set; }
    }

    internal enum WitDefinitionKind
    {
        Alias,
        Use,
        Record,
        Variant,
        Enum,
        Flags,
        Resource,
    }

    /// <summary>A field of a record, a case of a variant or an enum, a flag, or a parameter.</summary>
    internal sealed class WitMember
    {
        public WitMember(string name, WitType? type, string? documentation, WitSpan span)
        {
            Name = name;
            Type = type;
            Documentation = documentation;
            Span = span;
        }

        public string Name { get; }
        public WitType? Type { get; }
        public string? Documentation { get; }
        public WitSpan Span { get; }
    }

    internal sealed class WitTypeDefinition
    {
        public WitTypeDefinition(WitDefinitionKind kind, string name, WitSpan span)
        {
            Kind = kind;
            Name = name;
            Span = span;
        }

        public WitDefinitionKind Kind { get; }
        public string Name { get; }
        public WitSpan Span { get; }
        public string? Documentation { get; set; }
        public WitGate? Gate { get; set; }
        public WitContainer? Container { get; set; }

        /// <summary>The fields, cases or flags.</summary>
        public List<WitMember> Members { get; } = new List<WitMember>();

        /// <summary>The constructor, methods and static functions of a resource.</summary>
        public List<WitFunction> Functions { get; } = new List<WitFunction>();

        /// <summary>The type of an alias.</summary>
        public WitType? Type { get; set; }

        /// <summary>Where a "use" takes the type from.</summary>
        public WitPath? UsePath { get; set; }
        public string? UseName { get; set; }

        /// <summary>The definition that a "use" stands for.</summary>
        public WitTypeDefinition? Target { get; set; }
    }

    internal enum WitFunctionKind
    {
        Freestanding,
        Constructor,
        Method,
        Static,
    }

    internal sealed class WitFunction
    {
        public WitFunction(WitFunctionKind kind, string name, bool isAsync, List<WitMember> parameters, WitType? result, WitSpan span)
        {
            Kind = kind;
            Name = name;
            IsAsync = isAsync;
            Parameters = parameters;
            Result = result;
            Span = span;
        }

        public WitFunctionKind Kind { get; }
        public string Name { get; }
        public bool IsAsync { get; }
        public List<WitMember> Parameters { get; }
        public WitType? Result { get; }
        public WitSpan Span { get; }
        public string? Documentation { get; set; }
        public WitGate? Gate { get; set; }
    }

    /// <summary>The conditions of an item: "@since", "@unstable" and "@deprecated".</summary>
    internal sealed class WitGate
    {
        public WitVersion? Since { get; set; }
        public string? UnstableFeature { get; set; }
    }

    /// <summary>The name of an interface or a world: "name" or "namespace:package/name@version".</summary>
    internal sealed class WitPath
    {
        public WitPath(string? packageName, string name, WitVersion? version, WitSpan span)
        {
            PackageName = packageName;
            Name = name;
            Version = version;
            Span = span;
        }

        /// <summary>"namespace:package", or null for a name of the same package.</summary>
        public string? PackageName { get; }
        public string Name { get; }
        public WitVersion? Version { get; }
        public WitSpan Span { get; }

        public override string ToString() => (PackageName is null ? "" : PackageName + "/") + Name + (Version is null ? "" : "@" + Version);
    }

    /// <summary>What an interface and a world have in common.</summary>
    internal abstract class WitContainer
    {
        protected WitContainer(string name, WitPackage package, WitSpan span)
        {
            Name = name;
            Package = package;
            Span = span;
        }

        public string Name { get; }
        public WitPackage Package { get; }
        public WitSpan Span { get; }
        public string? Documentation { get; set; }
        public WitGate? Gate { get; set; }
        public List<WitTypeDefinition> Types { get; } = new List<WitTypeDefinition>();

        /// <summary>The "use ... as ..." items at the top of the file.</summary>
        public Dictionary<string, WitPath> FileAliases { get; set; } = new Dictionary<string, WitPath>();

        public bool IsResolved { get; set; }

        public WitTypeDefinition? FindType(string name) => Types.FirstOrDefault(type => type.Name == name);
    }

    internal sealed class WitInterface : WitContainer
    {
        public WitInterface(string name, WitPackage package, WitSpan span, bool isInline) : base(name, package, span) => IsInline = isInline;

        /// <summary>Whether it is written in an import or export of a world.</summary>
        public bool IsInline { get; }

        /// <summary>The world of an inline interface.</summary>
        public WitWorld? World { get; set; }

        public List<WitFunction> Functions { get; } = new List<WitFunction>();

        /// <summary>The name in the imports and exports of a component.</summary>
        public string Id => IsInline ? Name : Package.GetItemId(Name);
    }

    /// <summary>An import or export of a world.</summary>
    internal sealed class WitWorldItem
    {
        public WitWorldItem(bool isExport, WitSpan span)
        {
            IsExport = isExport;
            Span = span;
        }

        public bool IsExport { get; }
        public WitSpan Span { get; }
        public WitGate? Gate { get; set; }
        public string? Documentation { get; set; }

        /// <summary>The path of an interface, or null for a function or an inline interface.</summary>
        public WitPath? Path { get; set; }
        public WitInterface? Interface { get; set; }
        public WitFunction? Function { get; set; }
    }

    internal sealed class WitInclude
    {
        public WitInclude(WitPath path)
        {
            Path = path;
        }

        public WitPath Path { get; }
        public WitGate? Gate { get; set; }
        public Dictionary<string, string> Names { get; } = new Dictionary<string, string>();
    }

    internal sealed class WitWorld : WitContainer
    {
        public WitWorld(string name, WitPackage package, WitSpan span) : base(name, package, span)
        {
        }

        public List<WitWorldItem> Items { get; } = new List<WitWorldItem>();
        public List<WitInclude> Includes { get; } = new List<WitInclude>();
    }

    internal sealed class WitVersion : IEquatable<WitVersion>
    {
        private static readonly char[] s_separators = new[] { '-', '+' };

        public WitVersion(string text)
        {
            Text = text;
            int end = text.IndexOfAny(s_separators);
            string[] parts = (end < 0 ? text : text.Substring(0, end)).Split('.');
            Numbers = (int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));
            IsPrerelease = end >= 0 && text[end] == '-';
        }

        public string Text { get; }
        public (int Major, int Minor, int Patch) Numbers { get; }
        public bool IsPrerelease { get; }

        /// <summary>Whether an item that exists since <paramref name="since"/> is in a package with this version.</summary>
        public bool Includes(WitVersion since)
        {
            int order = Numbers.CompareTo(since.Numbers);
            return order > 0 || (order == 0 && (!IsPrerelease || since.IsPrerelease));
        }

        public bool Equals(WitVersion? other) => other is not null && other.Text == Text;
        public override bool Equals(object? obj) => Equals(obj as WitVersion);
        public override int GetHashCode() => Text.GetHashCode();
        public override string ToString() => Text;
    }

    internal sealed class WitPackage
    {
        public WitPackage(string name, WitVersion? version)
        {
            Name = name;
            Version = version;
        }

        /// <summary>"namespace:package".</summary>
        public string Name { get; }
        public WitVersion? Version { get; }
        public List<WitInterface> Interfaces { get; } = new List<WitInterface>();
        public List<WitWorld> Worlds { get; } = new List<WitWorld>();

        /// <summary>The name with the version.</summary>
        public string Id => Version is null ? Name : Name + "@" + Version;

        public string GetItemId(string item) => Name + "/" + item + (Version is null ? "" : "@" + Version);
    }
}
