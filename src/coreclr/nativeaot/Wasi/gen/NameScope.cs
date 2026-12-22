// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using System.Text;
using ILCompiler.Wit;

#nullable enable

namespace ILCompiler.WitGenerator
{
    /// <summary>The C# names of WIT names, unique in their scope.</summary>
    internal sealed class NameScope
    {
        private static readonly HashSet<string> s_keywords = new HashSet<string>
        {
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
            "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
            "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
            "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
            "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
            "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
            "using", "virtual", "void", "volatile", "while", "await", "scope", "scoped", "field", "value", "var", "dynamic",
        };

        private readonly HashSet<string> _used = new HashSet<string>
        {
            "Equals", "Finalize", "GetHashCode", "GetType", "MemberwiseClone", "ReferenceEquals", "ToString",
        };

        /// <param name="reserved">Names that are taken.</param>
        public NameScope(params string[] reserved) => _used.UnionWith(reserved);

        /// <summary>Returns a name that is not taken yet, and takes it.</summary>
        public string Add(string name)
        {
            string result = name;
            for (int i = 2; !_used.Add(result); i++)
            {
                result = name + i;
            }
            return result;
        }

        /// <summary>
        /// Returns the name of a method for a function, in a type with the given name. C# does not allow a member with the name
        /// of its type.
        /// </summary>
        public static string GetMethodName(WitFunction function, string typeName)
        {
            string name = ToPascalCase(function.Name) + (function.IsAsync ? "Async" : "");
            return name == typeName ? "Invoke" : name;
        }

        /// <summary>
        /// Returns the name of the method for the constructor or a static function of an exported resource, which are in the
        /// interface of the exported functions.
        /// </summary>
        public static string GetStaticName(WitFunction function, string resource) =>
            function.Kind == WitFunctionKind.Constructor ? "Create" + resource : resource + GetMethodName(function, "");

        /// <summary>"DNS-error-payload" is "DnsErrorPayload".</summary>
        public static string ToPascalCase(string name)
        {
            StringBuilder result = new StringBuilder();
            foreach (string word in name.Split('-'))
            {
                result.Append(char.ToUpperInvariant(word[0])).Append(word.Substring(1).ToLowerInvariant());
            }
            return result.ToString();
        }

        public static string ToCamelCase(string name)
        {
            string result = ToPascalCase(name);
            result = char.ToLowerInvariant(result[0]) + result.Substring(1);
            return s_keywords.Contains(result) ? "@" + result : result;
        }

        /// <summary>"wasi:http" is "Wasi.Http".</summary>
        public static string ToNamespace(string package) => string.Join(".", package.Split(':').Select(ToPascalCase));
    }
}
