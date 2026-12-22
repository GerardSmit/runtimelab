// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;

#nullable enable

namespace ILCompiler.WitGenerator
{
    internal sealed class CodeWriter
    {
        private readonly StringBuilder _text = new StringBuilder();
        private int _indent;
        private int _variables;

        public CodeWriter(int indent = 0) => _indent = indent;

        public int Indent => _indent;
        public int Length => _text.Length;

        /// <summary>Returns a name for a variable. WIT names have no underscore, so it is not the one of a parameter.</summary>
        public string NewVariable(string name) => $"{name}_{++_variables}";

        public void Line(string line = "")
        {
            if (line.Length != 0)
            {
                _text.Append(' ', _indent * 4).Append(line);
            }
            _text.Append('\n');
        }

        public void Open(string? line = null)
        {
            if (line is not null)
            {
                Line(line);
            }
            Line("{");
            _indent++;
        }

        public void Close(string end = "}")
        {
            _indent--;
            Line(end);
        }

        /// <summary>Adds text that is already indented.</summary>
        public void Append(string text) => _text.Append(text);

        public override string ToString() => _text.ToString();
    }
}
