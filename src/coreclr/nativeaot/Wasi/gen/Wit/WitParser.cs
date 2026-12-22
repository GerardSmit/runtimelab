// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

#nullable enable

namespace ILCompiler.Wit
{
    /// <summary>
    /// Reads a WIT file, as described by "WIT.md" of the component model. Keywords are names where the grammar allows no
    /// keyword; "%" in front of a name is only needed where it does.
    /// </summary>
    internal sealed class WitParser
    {
        private enum TokenKind
        {
            End,
            Id,
            Integer,
            Symbol,
        }

        private readonly WitSource _source;
        private readonly string _text;
        private readonly Dictionary<string, WitPath> _aliases = new Dictionary<string, WitPath>();

        // The current token.
        private TokenKind _kind;
        private string _value = "";
        private bool _isEscaped;
        private int _start;
        private int _end;
        private string? _documentation;
        // The end of the token before it.
        private int _previousEnd;

        private WitParser(WitSource source)
        {
            _source = source;
            _text = source.Text;
            Next();
        }

        /// <summary>
        /// Reads a file and adds its interfaces and worlds to the package that <paramref name="getPackage"/> returns for the
        /// name in the file. The name is null when the file has none; another file of the package has it then.
        /// </summary>
        public static void Parse(WitSource source, Func<string?, WitVersion?, WitSpan, WitPackage> getPackage) =>
            new WitParser(source).ParseFile(getPackage);

        /// <summary>Returns the name of the package at the top of a file, or null.</summary>
        public static (string Name, WitVersion? Version, WitSpan Span)? ReadPackageName(WitSource source)
        {
            WitParser parser = new WitParser(source);
            if (!parser.IsKeyword("package"))
            {
                return null;
            }
            (string Name, WitVersion? Version, WitSpan Span) package = parser.ParsePackageName();
            return parser.IsSymbol(";") ? package : null;
        }

        private void ParseFile(Func<string?, WitVersion?, WitSpan, WitPackage> getPackage)
        {
            WitPackage? package = null;
            bool isFirst = true;
            while (_kind != TokenKind.End)
            {
                if (IsKeyword("package"))
                {
                    (string name, WitVersion? version, WitSpan span) = ParsePackageName();
                    if (TrySymbol("{"))
                    {
                        WitPackage nested = getPackage(name, version, span);
                        while (!TrySymbol("}"))
                        {
                            ParsePackageItem(() => nested);
                        }
                    }
                    else
                    {
                        if (!isFirst)
                        {
                            throw new WitSyntaxException("The name of the package has to be the first item of the file.", span);
                        }
                        ExpectSymbol(";");
                        package = getPackage(name, version, span);
                    }
                }
                else
                {
                    WitSpan span = CurrentSpan;
                    ParsePackageItem(() => package ??= getPackage(null, null, span));
                }
                isFirst = false;
            }
        }

        private (string, WitVersion?, WitSpan) ParsePackageName()
        {
            ExpectKeyword("package");
            int start = _start;
            string name = ParseId();
            ExpectSymbol(":");
            name += ":" + ParseId();
            if (IsSymbol(":") || IsSymbol("/"))
            {
                throw Error("Nested package namespaces are not supported.");
            }
            WitVersion? version = TryParseVersion();
            return (name, version, SpanFrom(start));
        }

        private void ParsePackageItem(Func<WitPackage> getPackage)
        {
            string? documentation = _documentation;
            WitGate? gate = ParseGate();
            if (IsKeyword("interface"))
            {
                Next();
                WitSpan span = CurrentSpan;
                WitInterface item = new WitInterface(ParseId(), getPackage(), span, isInline: false) { Documentation = documentation, Gate = gate };
                ParseInterfaceBody(item);
                item.Package.Interfaces.Add(item);
            }
            else if (IsKeyword("world"))
            {
                Next();
                WitSpan span = CurrentSpan;
                WitWorld item = new WitWorld(ParseId(), getPackage(), span) { Documentation = documentation, Gate = gate, FileAliases = _aliases };
                ParseWorldBody(item);
                item.Package.Worlds.Add(item);
            }
            else if (IsKeyword("use"))
            {
                Next();
                WitPath path = ParsePath();
                string alias = path.Name;
                if (IsKeyword("as"))
                {
                    Next();
                    alias = ParseId();
                }
                ExpectSymbol(";");
                if (_aliases.ContainsKey(alias))
                {
                    throw new WitSyntaxException($"The file already has an interface '{alias}'.", path.Span);
                }
                _aliases.Add(alias, path);
            }
            else
            {
                throw Error("Expected 'package', 'interface', 'world' or 'use'.");
            }
        }

        private void ParseInterfaceBody(WitInterface item)
        {
            item.FileAliases = _aliases;
            ExpectSymbol("{");
            while (!TrySymbol("}"))
            {
                string? documentation = _documentation;
                WitGate? gate = ParseGate();
                if (TryParseTypeItem(item, documentation, gate))
                {
                    continue;
                }
                WitFunction function = ParseNamedFunction(allowStatic: false);
                function.Documentation = documentation;
                function.Gate = gate;
                ExpectSymbol(";");
                item.Functions.Add(function);
            }
        }

        private void ParseWorldBody(WitWorld world)
        {
            ExpectSymbol("{");
            while (!TrySymbol("}"))
            {
                string? documentation = _documentation;
                WitGate? gate = ParseGate();
                if (IsKeyword("import") || IsKeyword("export"))
                {
                    bool isExport = _value == "export";
                    Next();
                    WitWorldItem item = ParseWorldItem(world, isExport);
                    item.Documentation = documentation;
                    item.Gate = gate;
                    if (item.Function is not null)
                    {
                        item.Function.Documentation = documentation;
                    }
                    if (item.Interface is not null)
                    {
                        item.Interface.Documentation = documentation;
                    }
                    world.Items.Add(item);
                }
                else if (IsKeyword("include"))
                {
                    Next();
                    WitInclude include = new WitInclude(ParsePath()) { Gate = gate };
                    if (IsKeyword("with"))
                    {
                        Next();
                        ExpectSymbol("{");
                        ParseList("}", () =>
                        {
                            string name = ParseId();
                            ExpectKeyword("as");
                            include.Names[name] = ParseId();
                        });
                        TrySymbol(";");
                    }
                    else
                    {
                        ExpectSymbol(";");
                    }
                    world.Includes.Add(include);
                }
                else if (!TryParseTypeItem(world, documentation, gate))
                {
                    throw Error("Expected 'import', 'export', 'include', 'use' or a type.");
                }
            }
        }

        private WitWorldItem ParseWorldItem(WitWorld world, bool isExport)
        {
            int start = _start;
            // "name: func", "name: interface" or a path, which can also start with "name:".
            string name = ParseId();
            WitSpan nameSpan = SpanFrom(start);
            if (!IsSymbol(":"))
            {
                WitPath local = ParsePathRest(name, start);
                ExpectSymbol(";");
                return new WitWorldItem(isExport, local.Span) { Path = local };
            }
            Next();
            if (IsKeyword("func") || IsKeyword("async"))
            {
                WitFunction function = ParseFunction(WitFunctionKind.Freestanding, name, nameSpan);
                ExpectSymbol(";");
                return new WitWorldItem(isExport, nameSpan) { Function = function };
            }
            if (IsKeyword("interface"))
            {
                Next();
                WitInterface item = new WitInterface(name, world.Package, nameSpan, isInline: true) { World = world };
                ParseInterfaceBody(item);
                return new WitWorldItem(isExport, nameSpan) { Interface = item };
            }

            string package = name + ":" + ParseId();
            if (!IsSymbol("/"))
            {
                throw Error("Expected 'func', 'interface' or the name of an interface.");
            }
            WitPath path = ParsePathInPackage(package, start);
            ExpectSymbol(";");
            return new WitWorldItem(isExport, path.Span) { Path = path };
        }

        private bool TryParseTypeItem(WitContainer container, string? documentation, WitGate? gate)
        {
            // "type: func()" is a function.
            if (_kind != TokenKind.Id || _isEscaped || PeekIsColon())
            {
                return false;
            }

            WitTypeDefinition definition;
            switch (_value)
            {
                case "use":
                    ParseUse(container, gate);
                    return true;
                case "type":
                {
                    Next();
                    WitSpan span = CurrentSpan;
                    string name = ParseId();
                    ExpectSymbol("=");
                    definition = new WitTypeDefinition(WitDefinitionKind.Alias, name, span) { Type = ParseType() };
                    ExpectSymbol(";");
                    break;
                }
                case "record":
                    definition = ParseMembers(WitDefinitionKind.Record);
                    break;
                case "variant":
                    definition = ParseMembers(WitDefinitionKind.Variant);
                    break;
                case "enum":
                    definition = ParseMembers(WitDefinitionKind.Enum);
                    break;
                case "flags":
                    definition = ParseMembers(WitDefinitionKind.Flags);
                    break;
                case "resource":
                    definition = ParseResource();
                    break;
                default:
                    return false;
            }
            definition.Documentation = documentation;
            definition.Gate = gate;
            definition.Container = container;
            container.Types.Add(definition);
            return true;
        }

        private void ParseUse(WitContainer container, WitGate? gate)
        {
            ExpectKeyword("use");
            WitPath path = ParsePath();
            ExpectSymbol(".");
            ExpectSymbol("{");
            ParseList("}", () =>
            {
                WitSpan span = CurrentSpan;
                string name = ParseId();
                string alias = name;
                if (IsKeyword("as"))
                {
                    Next();
                    alias = ParseId();
                }
                container.Types.Add(new WitTypeDefinition(WitDefinitionKind.Use, alias, span)
                {
                    UsePath = path,
                    UseName = name,
                    Gate = gate,
                    Container = container,
                });
            });
            ExpectSymbol(";");
        }

        private WitTypeDefinition ParseMembers(WitDefinitionKind kind)
        {
            Next();
            WitSpan span = CurrentSpan;
            WitTypeDefinition definition = new WitTypeDefinition(kind, ParseId(), span);
            ExpectSymbol("{");
            ParseList("}", () =>
            {
                string? documentation = _documentation;
                WitSpan memberSpan = CurrentSpan;
                string name = ParseId();
                WitType? type = null;
                if (kind == WitDefinitionKind.Record)
                {
                    ExpectSymbol(":");
                    type = ParseType();
                }
                else if (kind == WitDefinitionKind.Variant && TrySymbol("("))
                {
                    type = ParseType();
                    ExpectSymbol(")");
                }
                if (definition.Members.Any(member => member.Name == name))
                {
                    throw new WitSyntaxException($"'{definition.Name}' already has '{name}'.", memberSpan);
                }
                definition.Members.Add(new WitMember(name, type, documentation, memberSpan));
            });
            if (definition.Members.Count == 0)
            {
                throw new WitSyntaxException($"'{definition.Name}' is empty.", span);
            }
            if (kind == WitDefinitionKind.Flags && definition.Members.Count > 32)
            {
                throw new WitSyntaxException($"'{definition.Name}' has more than 32 flags.", span);
            }
            return definition;
        }

        private WitTypeDefinition ParseResource()
        {
            Next();
            WitSpan span = CurrentSpan;
            WitTypeDefinition definition = new WitTypeDefinition(WitDefinitionKind.Resource, ParseId(), span);
            if (TrySymbol(";"))
            {
                return definition;
            }
            ExpectSymbol("{");
            while (!TrySymbol("}"))
            {
                string? documentation = _documentation;
                WitGate? gate = ParseGate();
                WitFunction function;
                WitSpan functionSpan = CurrentSpan;
                if (IsKeyword("constructor") && !PeekIsColon())
                {
                    Next();
                    List<WitMember> parameters = ParseParameters();
                    WitType? result = TrySymbol("->") ? ParseType() : null;
                    if (definition.Functions.Any(other => other.Kind == WitFunctionKind.Constructor))
                    {
                        throw new WitSyntaxException($"'{definition.Name}' already has a constructor.", functionSpan);
                    }
                    function = new WitFunction(WitFunctionKind.Constructor, "constructor", isAsync: false, parameters, result, functionSpan);
                }
                else
                {
                    function = ParseNamedFunction(allowStatic: true);
                    if (definition.Functions.Any(other => other.Kind != WitFunctionKind.Constructor && other.Name == function.Name))
                    {
                        throw new WitSyntaxException($"'{definition.Name}' already has '{function.Name}'.", functionSpan);
                    }
                }
                function.Documentation = documentation;
                function.Gate = gate;
                ExpectSymbol(";");
                definition.Functions.Add(function);
            }
            return definition;
        }

        private WitFunction ParseNamedFunction(bool allowStatic)
        {
            WitSpan span = CurrentSpan;
            string name = ParseId();
            ExpectSymbol(":");
            if (allowStatic)
            {
                if (IsKeyword("static"))
                {
                    Next();
                    return ParseFunction(WitFunctionKind.Static, name, span);
                }
                return ParseFunction(WitFunctionKind.Method, name, span);
            }
            return ParseFunction(WitFunctionKind.Freestanding, name, span);
        }

        private WitFunction ParseFunction(WitFunctionKind kind, string name, WitSpan span)
        {
            bool isAsync = IsKeyword("async");
            if (isAsync)
            {
                Next();
            }
            ExpectKeyword("func");
            List<WitMember> parameters = ParseParameters();
            WitType? result = TrySymbol("->") ? ParseType() : null;
            return new WitFunction(kind, name, isAsync, parameters, result, span);
        }

        private List<WitMember> ParseParameters()
        {
            List<WitMember> parameters = new List<WitMember>();
            ExpectSymbol("(");
            ParseList(")", () =>
            {
                WitSpan span = CurrentSpan;
                string name = ParseId();
                ExpectSymbol(":");
                if (parameters.Any(parameter => parameter.Name == name))
                {
                    throw new WitSyntaxException($"The function already has a parameter '{name}'.", span);
                }
                parameters.Add(new WitMember(name, ParseType(), null, span));
            });
            return parameters;
        }

        private WitType ParseType()
        {
            int start = _start;
            bool isEscaped = _isEscaped;
            string name = ParseId();
            WitType Simple(WitTypeKind kind) => new WitType(kind, SpanFrom(start));
            WitType Named() => new WitType(WitTypeKind.Named, SpanFrom(start)) { Name = name };
            if (isEscaped)
            {
                return Named();
            }

            switch (name)
            {
                case "bool": return Simple(WitTypeKind.Bool);
                case "s8": return Simple(WitTypeKind.S8);
                case "u8": return Simple(WitTypeKind.U8);
                case "s16": return Simple(WitTypeKind.S16);
                case "u16": return Simple(WitTypeKind.U16);
                case "s32": return Simple(WitTypeKind.S32);
                case "u32": return Simple(WitTypeKind.U32);
                case "s64": return Simple(WitTypeKind.S64);
                case "u64": return Simple(WitTypeKind.U64);
                case "f32": return Simple(WitTypeKind.F32);
                case "f64": return Simple(WitTypeKind.F64);
                case "char": return Simple(WitTypeKind.Char);
                case "string": return Simple(WitTypeKind.String);
                case "error-context": return Simple(WitTypeKind.ErrorContext);
                case "list":
                {
                    ExpectSymbol("<");
                    WitType element = ParseType();
                    if (TrySymbol(","))
                    {
                        if (_kind != TokenKind.Integer || !uint.TryParse(_value, NumberStyles.None, CultureInfo.InvariantCulture, out uint length) || length == 0)
                        {
                            throw Error("Expected the length of the list.");
                        }
                        Next();
                        ExpectSymbol(">");
                        return new WitType(WitTypeKind.FixedList, SpanFrom(start), element) { Length = length };
                    }
                    ExpectSymbol(">");
                    return new WitType(WitTypeKind.List, SpanFrom(start), element);
                }
                case "map":
                {
                    ExpectSymbol("<");
                    WitType key = ParseType();
                    ExpectSymbol(",");
                    WitType value = ParseType();
                    ExpectSymbol(">");
                    return new WitType(WitTypeKind.Map, SpanFrom(start), key, value);
                }
                case "option":
                {
                    ExpectSymbol("<");
                    WitType element = ParseType();
                    ExpectSymbol(">");
                    return new WitType(WitTypeKind.Option, SpanFrom(start), element);
                }
                case "own":
                case "borrow":
                {
                    ExpectSymbol("<");
                    int nameStart = _start;
                    string resource = ParseId();
                    WitType element = new WitType(WitTypeKind.Named, SpanFrom(nameStart)) { Name = resource };
                    ExpectSymbol(">");
                    return new WitType(name == "own" ? WitTypeKind.Own : WitTypeKind.Borrow, SpanFrom(start), element);
                }
                case "stream":
                case "future":
                {
                    WitType? element = null;
                    if (TrySymbol("<"))
                    {
                        element = ParseType();
                        ExpectSymbol(">");
                    }
                    return new WitType(name == "stream" ? WitTypeKind.Stream : WitTypeKind.Future, SpanFrom(start), new[] { element });
                }
                case "result":
                {
                    WitType? ok = null;
                    WitType? error = null;
                    if (TrySymbol("<"))
                    {
                        if (!TrySymbol("_"))
                        {
                            ok = ParseType();
                        }
                        if (TrySymbol(","))
                        {
                            error = ParseType();
                        }
                        ExpectSymbol(">");
                    }
                    return new WitType(WitTypeKind.Result, SpanFrom(start), ok, error);
                }
                case "tuple":
                {
                    List<WitType?> elements = new List<WitType?>();
                    ExpectSymbol("<");
                    ParseList(">", () => elements.Add(ParseType()));
                    if (elements.Count == 0)
                    {
                        throw new WitSyntaxException("The tuple is empty.", SpanFrom(start));
                    }
                    return new WitType(WitTypeKind.Tuple, SpanFrom(start), elements.ToArray());
                }
                default:
                    return Named();
            }
        }

        private WitGate? ParseGate()
        {
            WitGate? gate = null;
            while (TrySymbol("@"))
            {
                gate ??= new WitGate();
                WitSpan span = CurrentSpan;
                string name = ParseId();
                ExpectSymbol("(");
                switch (name)
                {
                    case "since":
                        ExpectKeyword("version");
                        gate.Since = ParseVersion(IsSymbol("="));
                        break;
                    case "unstable":
                        ExpectKeyword("feature");
                        ExpectSymbol("=");
                        gate.UnstableFeature = ParseId();
                        break;
                    case "deprecated":
                        ExpectKeyword("version");
                        ParseVersion(IsSymbol("="));
                        break;
                    default:
                        throw new WitSyntaxException("Expected 'since', 'unstable' or 'deprecated'.", span);
                }
                // An older form has the feature of "since" here.
                if (TrySymbol(","))
                {
                    ExpectKeyword("feature");
                    ExpectSymbol("=");
                    ParseId();
                }
                ExpectSymbol(")");
            }
            return gate;
        }

        private WitPath ParsePath()
        {
            int start = _start;
            string name = ParseId();
            if (TrySymbol(":"))
            {
                return ParsePathInPackage(name + ":" + ParseId(), start);
            }
            return ParsePathRest(name, start);
        }

        private WitPath ParsePathInPackage(string package, int start)
        {
            ExpectSymbol("/");
            string name = ParseId();
            if (IsSymbol("/"))
            {
                throw Error("Nested package namespaces are not supported.");
            }
            WitVersion? version = TryParseVersion();
            return new WitPath(package, name, version, SpanFrom(start));
        }

        private WitPath ParsePathRest(string name, int start) => new WitPath(null, name, null, SpanFrom(start));

        private void ParseList(string end, Action parseItem)
        {
            while (!TrySymbol(end))
            {
                parseItem();
                if (!TrySymbol(","))
                {
                    ExpectSymbol(end);
                    break;
                }
            }
        }

        private WitVersion? TryParseVersion() => IsSymbol("@") ? ParseVersion(true) : null;

        // Reads the version after the current token, from the text: the tokens do not fit to it.
        private WitVersion ParseVersion(bool isExpected)
        {
            if (!isExpected)
            {
                throw Error("Expected a version.");
            }
            int position = _end;
            while (position < _text.Length && char.IsWhiteSpace(_text[position]))
            {
                position++;
            }
            int start = position;
            for (int part = 0; part < 3; part++)
            {
                int partStart = position;
                while (position < _text.Length && IsDigit(_text[position]))
                {
                    position++;
                }
                if (position == partStart || position - partStart > 9 || (part < 2 && (position >= _text.Length || _text[position++] != '.')))
                {
                    throw new WitSyntaxException("Expected a version such as '1.0.0'.", new WitSpan(_source, start, Math.Max(1, position - start)));
                }
            }
            foreach (char separator in "-+")
            {
                if (position < _text.Length && _text[position] == separator)
                {
                    position++;
                    // The '.' of "use package:interface@1.0.0-rc.{type}" is not part of the version.
                    while (position < _text.Length
                        && (IsLetter(_text[position]) || IsDigit(_text[position]) || _text[position] == '-'
                            || (_text[position] == '.' && position + 1 < _text.Length && (IsLetter(_text[position + 1]) || IsDigit(_text[position + 1])))))
                    {
                        position++;
                    }
                }
            }
            string text = _text.Substring(start, position - start);
            _end = position;
            Next();
            return new WitVersion(text);
        }

        private string ParseId()
        {
            if (_kind != TokenKind.Id)
            {
                throw Error("Expected a name.");
            }
            string value = _value;
            Next();
            return value;
        }

        private bool IsKeyword(string keyword) => _kind == TokenKind.Id && !_isEscaped && _value == keyword;
        private bool IsSymbol(string symbol) => _kind == TokenKind.Symbol && _value == symbol;

        private bool TrySymbol(string symbol)
        {
            if (!IsSymbol(symbol))
            {
                return false;
            }
            Next();
            return true;
        }

        private void ExpectKeyword(string keyword)
        {
            if (!IsKeyword(keyword))
            {
                throw Error($"Expected '{keyword}'.");
            }
            Next();
        }

        private void ExpectSymbol(string symbol)
        {
            if (!IsSymbol(symbol))
            {
                throw Error($"Expected '{symbol}'.");
            }
            Next();
        }

        private WitSpan CurrentSpan => new WitSpan(_source, _start, _end - _start);
        private WitSpan SpanFrom(int start) => new WitSpan(_source, start, _previousEnd - start);

        private WitSyntaxException Error(string message) => new WitSyntaxException(message, CurrentSpan);

        private bool PeekIsColon()
        {
            int position = _end;
            StringBuilder? documentation = null;
            SkipTrivia(ref position, ref documentation);
            return position < _text.Length && _text[position] == ':';
        }

        private static bool IsDigit(char c) => c >= '0' && c <= '9';
        private static bool IsLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

        private void Next()
        {
            _previousEnd = _end;
            StringBuilder? documentation = null;
            int position = _end;
            SkipTrivia(ref position, ref documentation);
            _documentation = documentation?.ToString().Trim('\n');
            _start = position;
            _isEscaped = false;
            if (position >= _text.Length)
            {
                _kind = TokenKind.End;
                _value = "";
                _end = position;
                return;
            }

            char c = _text[position];
            if (c == '%' || IsLetter(c))
            {
                _isEscaped = c == '%';
                int nameStart = _isEscaped ? position + 1 : position;
                int end = nameStart;
                while (end < _text.Length && (IsLetter(_text[end]) || IsDigit(_text[end]) || _text[end] == '-'))
                {
                    end++;
                }
                _kind = TokenKind.Id;
                _value = _text.Substring(nameStart, end - nameStart);
                _end = end;
                if (!IsValidName(_value))
                {
                    throw Error($"'{_value}' is not a name: words are in lower or in upper case, and separated by '-'.");
                }
                return;
            }
            if (IsDigit(c))
            {
                int end = position;
                while (end < _text.Length && IsDigit(_text[end]))
                {
                    end++;
                }
                _kind = TokenKind.Integer;
                _value = _text.Substring(position, end - position);
                _end = end;
                return;
            }

            _kind = TokenKind.Symbol;
            _value = c == '-' && position + 1 < _text.Length && _text[position + 1] == '>' ? "->" : c.ToString();
            _end = position + _value.Length;
            if (_value != "->" && "{}()<>:;,.=/@_".IndexOf(c) < 0)
            {
                throw Error($"'{c}' is not allowed here.");
            }
        }

        private static bool IsValidName(string name)
        {
            string[] words = name.Split('-');
            for (int i = 0; i < words.Length; i++)
            {
                string word = words[i];
                if (word.Length == 0 || (i == 0 && !IsLetter(word[0])) || (word.Any(c => c >= 'a' && c <= 'z') && word.Any(c => c >= 'A' && c <= 'Z')))
                {
                    return false;
                }
            }
            return true;
        }

        // Skips spaces and comments, and collects the documentation comments.
        private void SkipTrivia(ref int position, ref StringBuilder? documentation)
        {
            while (position < _text.Length)
            {
                char c = _text[position];
                if (char.IsWhiteSpace(c) || c == '\uFEFF')
                {
                    position++;
                }
                else if (c == '/' && position + 1 < _text.Length && _text[position + 1] == '/')
                {
                    int end = _text.IndexOf('\n', position);
                    end = end < 0 ? _text.Length : end;
                    if (position + 2 < _text.Length && _text[position + 2] == '/')
                    {
                        string line = _text.Substring(position + 3, end - position - 3).TrimEnd();
                        (documentation ??= new StringBuilder()).Append(line.StartsWith(" ", StringComparison.Ordinal) ? line.Substring(1) : line).Append('\n');
                    }
                    position = end;
                }
                else if (c == '/' && position + 1 < _text.Length && _text[position + 1] == '*')
                {
                    int start = position;
                    int depth = 0;
                    do
                    {
                        if (position + 1 >= _text.Length)
                        {
                            throw new WitSyntaxException("The comment has no end.", new WitSpan(_source, start, 2));
                        }
                        if (_text[position] == '/' && _text[position + 1] == '*')
                        {
                            depth++;
                            position += 2;
                        }
                        else if (_text[position] == '*' && _text[position + 1] == '/')
                        {
                            depth--;
                            position += 2;
                        }
                        else
                        {
                            position++;
                        }
                    }
                    while (depth > 0);
                    if (position - start > 5 && _text[start + 2] == '*')
                    {
                        documentation ??= new StringBuilder();
                        foreach (string line in _text.Substring(start + 3, position - start - 5).Split('\n'))
                        {
                            string trimmed = line.Trim();
                            documentation.Append(trimmed.StartsWith("*", StringComparison.Ordinal) ? trimmed.Substring(1).TrimStart() : trimmed).Append('\n');
                        }
                    }
                }
                else
                {
                    break;
                }
            }
        }
    }
}
