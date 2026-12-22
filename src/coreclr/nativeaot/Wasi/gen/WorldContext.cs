// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using ILCompiler.Wit;

#nullable enable

namespace ILCompiler.WitGenerator
{
    /// <summary>
    /// The C# type for an interface or a world: a static class with the imported functions, or an interface with the exported
    /// ones. The types of the interface are nested in it.
    /// </summary>
    internal sealed class Container
    {
        public Container(WitContainer source, bool isExport, string @namespace, Container? parent, string moduleName)
        {
            Source = source;
            IsExport = isExport;
            Namespace = @namespace;
            Parent = parent;
            ModuleName = moduleName;
            string name = NameScope.ToPascalCase(source.Name);
            Name = isExport ? "I" + name : name;
            InteropName = (parent is null ? "" : parent.Name) + Name + "Interop";
            Names = new NameScope(Name);
        }

        public WitContainer Source { get; }
        public bool IsExport { get; }
        public string Namespace { get; }

        /// <summary>The world of an inline interface.</summary>
        public Container? Parent { get; }

        /// <summary>The module of the imports, and the prefix of the exports.</summary>
        public string ModuleName { get; }
        public string Name { get; }

        /// <summary>The class with the imports, exports and conversions.</summary>
        public string InteropName { get; }
        public string QualifiedName => Namespace + "." + (Parent is null ? "" : Parent.Name + ".") + Name;
        public string FullName => "global::" + QualifiedName;
        public string FullInteropName => "global::" + Namespace + "." + InteropName;
        public bool IsWorld => Source is WitWorld;
        public NameScope Names { get; }
        public List<WitTypeDefinition> Types { get; } = new List<WitTypeDefinition>();
        public List<WitFunction> Functions { get; } = new List<WitFunction>();

        /// <summary>The C# names of the types.</summary>
        public Dictionary<WitTypeDefinition, string> TypeNames { get; } = new Dictionary<WitTypeDefinition, string>();
    }

    /// <summary>Finds the C# types of a world.</summary>
    internal sealed class WorldContext
    {
        private readonly Dictionary<WitContainer, Container> _imports = new Dictionary<WitContainer, Container>();
        private readonly Dictionary<WitContainer, Container> _exports = new Dictionary<WitContainer, Container>();

        /// <param name="world">The world.</param>
        /// <param name="getNamespace">Returns the namespace of a package.</param>
        public WorldContext(WitResolvedWorld world, Func<WitPackage, string> getNamespace)
        {
            World = world;
            string @namespace = getNamespace(world.World.Package);
            WorldImports = new Container(world.World, false, @namespace, null, "$root");
            WorldExports = new Container(world.World, true, @namespace, null, "");
            WorldImports.Types.AddRange(world.Types.Where(IsEmitted));
            WorldImports.Functions.AddRange(world.ImportedFunctions);
            WorldExports.Functions.AddRange(world.ExportedFunctions);
            Containers.Add(WorldImports);
            Containers.Add(WorldExports);

            void Add(WitInterface item, bool isExport)
            {
                Container container = new Container(item, isExport, item.IsInline ? @namespace : getNamespace(item.Package),
                    item.IsInline ? (isExport ? WorldExports : WorldImports) : null, item.Id);
                container.Types.AddRange(item.Types.Where(IsEmitted));
                container.Functions.AddRange(item.Functions);
                Containers.Add(container);
                (isExport ? _exports : _imports).Add(item, container);
            }
            world.ImportedInterfaces.ForEach(item => Add(item, false));
            world.ExportedInterfaces.ForEach(item => Add(item, true));

            foreach (Container container in Containers)
            {
                foreach (WitTypeDefinition type in container.Types)
                {
                    string name = NameScope.ToPascalCase(type.Name);
                    // C# does not allow a type in a type of the same name.
                    container.TypeNames.Add(type, container.Names.Add(name == container.Name ? name + type.Kind : name));
                }
            }
        }

        public WitResolvedWorld World { get; }
        public Container WorldImports { get; }
        public Container WorldExports { get; }
        public List<Container> Containers { get; } = new List<Container>();

        /// <summary>What writes the containers, to find the functions for a stream or future.</summary>
        public List<ContainerEmitter> Emitters { get; } = new List<ContainerEmitter>();

        private static bool IsEmitted(WitTypeDefinition type) => type.Kind is not (WitDefinitionKind.Use or WitDefinitionKind.Alias);

        /// <summary>Returns where the type of a definition is, for a use of it in an import or an export.</summary>
        public Container GetContainer(WitTypeDefinition definition, bool isExport)
        {
            WitContainer container = definition.Container!;
            if (container is WitWorld)
            {
                return WorldImports;
            }
            return isExport && _exports.TryGetValue(container, out Container? result) ? result : _imports[container];
        }

        public string GetTypeName(WitTypeDefinition definition, bool isExport)
        {
            Container container = GetContainer(definition, isExport);
            return container.FullName + "." + container.TypeNames[definition];
        }
    }
}
