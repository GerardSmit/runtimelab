// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;

#nullable enable

namespace ILCompiler.Wit
{
    /// <summary>
    /// A world to generate bindings for. The build passes the worlds of a project in a file with a line for each: its metadata,
    /// separated by tabs.
    /// </summary>
    internal readonly struct WitWorldReference
    {
        /// <summary>The extension of the file.</summary>
        public const string FileExtension = ".witbindings";

        private static readonly char[] s_separators = new[] { ',', ' ' };

        private WitWorldReference(string[] values)
        {
            string Get(int index) => index < values.Length ? values[index].Trim() : "";
            Path = Get(0);
            World = Get(1);
            Features = Get(2).Split(s_separators, StringSplitOptions.RemoveEmptyEntries);
            Namespace = Get(3);
            IsPublic = string.Equals(Get(4), "true", StringComparison.OrdinalIgnoreCase);
            HasAsync = Get(5) == "p3";
        }

        /// <summary>The WIT file, or the directory of a package.</summary>
        public string Path { get; }

        /// <summary>The name of the world, which can be empty when the package has only one.</summary>
        public string World { get; }

        /// <summary>The features of the "@unstable" items to include.</summary>
        public string[] Features { get; }

        /// <summary>The namespace in front of the ones of the packages, or an empty string.</summary>
        public string Namespace { get; }
        public bool IsPublic { get; }

        /// <summary>Whether the application can have async functions, streams and futures: its WASI version is "p3".</summary>
        public bool HasAsync { get; }

        public static IEnumerable<WitWorldReference> Parse(string text) =>
            text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Trim().Length != 0).Select(line => new WitWorldReference(line.Split('\t')));
    }
}
