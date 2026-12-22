// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using System.Text;

#nullable enable

namespace ILCompiler.Wit
{
    /// <summary>
    /// Writes a world with the interfaces that it needs as one WIT file, for the linker, which takes the component type of an
    /// application from a file with one world.
    /// </summary>
    internal sealed class WitWriter
    {
        private readonly StringBuilder _text = new StringBuilder();
        // The package that the text is in.
        private WitPackage _package;
        private int _indent;

        private WitWriter(WitPackage package) => _package = package;

        public static string Write(WitResolvedWorld world)
        {
            WitPackage main = world.World.Package;
            WitWriter writer = new WitWriter(main);
            writer.Line($"package {main.Id};");
            writer.Line();
            writer.WriteWorld(world);
            foreach (IGrouping<WitPackage, WitInterface> package in world.Interfaces.Where(item => !item.IsInline).GroupBy(item => item.Package))
            {
                if (package.Key == main)
                {
                    writer.WriteInterfaces(package);
                }
            }
            foreach (IGrouping<WitPackage, WitInterface> package in world.Interfaces.Where(item => !item.IsInline).GroupBy(item => item.Package))
            {
                if (package.Key != main)
                {
                    writer.Line();
                    writer._package = package.Key;
                    writer.Open($"package {package.Key.Id}");
                    writer.WriteInterfaces(package);
                    writer.Close();
                }
            }
            return writer._text.ToString();
        }

        /// <summary>Writes one interface, to compare it with another one of the same name.</summary>
        public static string Write(WitInterface item)
        {
            WitWriter writer = new WitWriter(item.Package);
            writer.WriteInterface(item);
            return writer._text.ToString();
        }

        private void WriteWorld(WitResolvedWorld world)
        {
            Open($"world {GetName(world.World.Name)}");
            WriteTypes(world.Types);
            foreach (WitWorldItem item in world.Items)
            {
                string keyword = item.IsExport ? "export" : "import";
                if (item.Function is not null)
                {
                    Line($"{keyword} {GetFunction(item.Function)};");
                }
                else if (item.Interface!.IsInline)
                {
                    Open($"{keyword} {GetName(item.Interface.Name)}: interface");
                    WriteInterfaceBody(item.Interface);
                    Close();
                }
                else
                {
                    Line($"{keyword} {GetPath(item.Interface)};");
                }
            }
            Close();
        }

        private void WriteInterfaces(IEnumerable<WitInterface> interfaces)
        {
            foreach (WitInterface item in interfaces)
            {
                WriteInterface(item);
            }
        }

        private void WriteInterface(WitInterface item)
        {
            Line();
            Open($"interface {GetName(item.Name)}");
            WriteInterfaceBody(item);
            Close();
        }

        private void WriteInterfaceBody(WitInterface item)
        {
            WriteTypes(item.Types);
            foreach (WitFunction function in item.Functions)
            {
                Line($"{GetFunction(function)};");
            }
        }

        private void WriteTypes(IEnumerable<WitTypeDefinition> types)
        {
            foreach (WitTypeDefinition type in types)
            {
                string name = GetName(type.Name);
                switch (type.Kind)
                {
                    case WitDefinitionKind.Use:
                        string use = GetName(type.UseName!) + (type.UseName == type.Name ? "" : " as " + name);
                        Line($"use {GetPath((WitInterface)type.Target!.Container!)}.{{{use}}};");
                        break;
                    case WitDefinitionKind.Alias:
                        Line($"type {name} = {GetType(type.Type!)};");
                        break;
                    case WitDefinitionKind.Resource:
                        if (type.Functions.Count == 0)
                        {
                            Line($"resource {name};");
                            break;
                        }
                        Open($"resource {name}");
                        foreach (WitFunction function in type.Functions)
                        {
                            Line($"{GetFunction(function)};");
                        }
                        Close();
                        break;
                    default:
                        Open($"{type.Kind.ToString().ToLowerInvariant()} {name}");
                        foreach (WitMember member in type.Members)
                        {
                            Line(GetName(member.Name) + (member.Type is null ? "," : type.Kind == WitDefinitionKind.Record ? $": {GetType(member.Type)}," : $"({GetType(member.Type)}),"));
                        }
                        Close();
                        break;
                }
            }
        }

        // "%" makes a name of a word that can be a keyword.
        private static string GetName(string name) => "%" + name;

        // An interface of the same package has no other name than its own.
        private string GetPath(WitInterface item) => item.Package == _package ? GetName(item.Name) : item.Id;

        private static string GetFunction(WitFunction function)
        {
            string signature = "(" + string.Join(", ", function.Parameters.Select(parameter => $"{GetName(parameter.Name)}: {GetType(parameter.Type!)}")) + ")"
                + (function.Result is null ? "" : " -> " + GetType(function.Result));
            return function.Kind == WitFunctionKind.Constructor
                ? "constructor" + signature
                : $"{GetName(function.Name)}: {(function.Kind == WitFunctionKind.Static ? "static " : "")}{(function.IsAsync ? "async " : "")}func{signature}";
        }

        private static string GetType(WitType type)
        {
            switch (type.Kind)
            {
                case WitTypeKind.Named:
                    return GetName(type.Name!);
                case WitTypeKind.ErrorContext:
                    return "error-context";
                case WitTypeKind.FixedList:
                    return $"list<{GetType(type.Arguments[0]!)}, {type.Length}>";
                case WitTypeKind.Result:
                    return type.Arguments[1] is WitType error
                        ? $"result<{(type.Arguments[0] is WitType ok ? GetType(ok) : "_")}, {GetType(error)}>"
                        : type.Arguments[0] is WitType value ? $"result<{GetType(value)}>" : "result";
                default:
                    string name = type.Kind.ToString().ToLowerInvariant();
                    return type.Arguments.Length == 0 || type.Arguments[0] is null
                        ? name
                        : $"{name}<{string.Join(", ", type.Arguments.Select(argument => GetType(argument!)))}>";
            }
        }

        private void Open(string line)
        {
            Line(line + " {");
            _indent++;
        }

        private void Close()
        {
            _indent--;
            Line("}");
        }

        private void Line(string line = "")
        {
            if (line.Length != 0)
            {
                _text.Append(' ', _indent * 2).Append(line);
            }
            _text.Append('\n');
        }
    }
}
