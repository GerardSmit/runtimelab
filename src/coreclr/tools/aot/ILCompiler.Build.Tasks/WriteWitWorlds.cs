// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using ILCompiler.Wit;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Build.Tasks
{
    /// <summary>
    /// Writes each world that the source generator makes bindings for to a WIT file of its own, with the interfaces that it needs.
    /// The linker reads the component type of an application from such files.
    /// </summary>
    public class WriteWitWorlds : Task
    {
        /// <summary>The file with the worlds that the source generator gets, see WitWorldReference.</summary>
        [Required]
        public string List { get; set; }

        /// <summary>The WIT files.</summary>
        [Required]
        public ITaskItem[] Files { get; set; }

        [Required]
        public string OutputDirectory { get; set; }

        [Output]
        public ITaskItem[] WorldFiles { get; set; }

        public override bool Execute()
        {
            WitSource[] sources = Files.Select(file => new WitSource(file.ItemSpec, File.ReadAllText(file.ItemSpec))).ToArray();
            List<ITaskItem> worlds = new List<ITaskItem>();
            foreach (WitWorldReference reference in WitWorldReference.Parse(File.ReadAllText(List)))
            {
                try
                {
                    WitResolvedWorld world = WitResolver.Resolve(reference.Path, sources.Where(source => WitResolver.IsSourceOf(reference.Path, source.Path)), reference.World, reference.Features);
                    string path = Path.Combine(OutputDirectory, $"{worlds.Count}-{world.World.Name}.wit");
                    string text = WitWriter.Write(world);
                    if (!File.Exists(path) || File.ReadAllText(path) != text)
                    {
                        File.WriteAllText(path, text);
                    }
                    worlds.Add(new TaskItem(path));
                }
                catch (WitSyntaxException exception)
                {
                    WitSpan span = exception.Span;
                    (int line, int column) = span.Source.GetPosition(span.Start);
                    Log.LogError("Wit", "WIT0001", null, span.Source.Path, line + 1, column + 1, 0, 0, "{0}", exception.Message);
                }
            }
            WorldFiles = worlds.ToArray();
            return !Log.HasLoggedErrors;
        }
    }
}
