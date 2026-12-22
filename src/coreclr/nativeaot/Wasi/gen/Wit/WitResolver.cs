// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;

#nullable enable

namespace ILCompiler.Wit
{
    /// <summary>A world with everything it imports and exports.</summary>
    internal sealed class WitResolvedWorld
    {
        public WitResolvedWorld(WitWorld world) => World = world;

        public WitWorld World { get; }

        /// <summary>The types of the world, with the ones of the worlds that it includes.</summary>
        public List<WitTypeDefinition> Types { get; } = new List<WitTypeDefinition>();

        /// <summary>The imported interfaces, each after the ones that it takes types from.</summary>
        public List<WitInterface> ImportedInterfaces { get; } = new List<WitInterface>();
        public List<WitInterface> ExportedInterfaces { get; } = new List<WitInterface>();
        public List<WitFunction> ImportedFunctions { get; } = new List<WitFunction>();
        public List<WitFunction> ExportedFunctions { get; } = new List<WitFunction>();

        /// <summary>The imports and exports as the world and the worlds that it includes have them.</summary>
        public List<WitWorldItem> Items { get; } = new List<WitWorldItem>();

        public IEnumerable<WitInterface> Interfaces => ImportedInterfaces.Concat(ExportedInterfaces).Distinct();
    }

    /// <summary>Resolves the names of a world in a WIT file, or in the directory of a package with its dependencies in "deps".</summary>
    internal sealed class WitResolver
    {
        private readonly List<WitPackage> _packages = new List<WitPackage>();
        private readonly Dictionary<WitPackage, WitSpan> _packageSpans = new Dictionary<WitPackage, WitSpan>();
        private readonly HashSet<string> _features;

        private WitResolver(IEnumerable<string> features) => _features = new HashSet<string>(features);

        /// <summary>Resolves a world.</summary>
        /// <param name="root">The WIT file or the directory.</param>
        /// <param name="sources">The WIT files, of which the ones that <paramref name="root"/> does not have are left out.</param>
        /// <param name="worldName">The world, which can be null when the package has only one.</param>
        /// <param name="features">The features whose "@unstable" items are included.</param>
        public static WitResolvedWorld Resolve(string root, IEnumerable<WitSource> sources, string? worldName, IEnumerable<string> features)
        {
            WitResolver resolver = new WitResolver(features);
            WitPackage main = resolver.Load(Normalize(root), sources);
            foreach (WitPackage package in resolver._packages)
            {
                resolver.RemoveGated(package);
            }
            return resolver.ResolveWorld(resolver.FindWorld(main, worldName));
        }

        /// <summary>Whether a WIT file belongs to a file or directory: its own files, and the ones of the packages in "deps".</summary>
        public static bool IsSourceOf(string root, string path)
        {
            root = Normalize(root);
            path = Normalize(path);
            return string.Equals(path, root, StringComparison.OrdinalIgnoreCase) || GetGroup(root, path) is not null;
        }

        private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');

        // Returns "" for a file of the package, the directory or file in "deps" for one of a dependency, and null for others.
        private static string? GetGroup(string root, string path)
        {
            if (!path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            string[] parts = path.Substring(root.Length + 1).Split('/');
            return parts.Length == 1 ? "" : parts[0] == "deps" && parts.Length <= 3 ? parts[1] : null;
        }

        private WitPackage Load(string root, IEnumerable<WitSource> sources)
        {
            Dictionary<string, List<WitSource>> groups = new Dictionary<string, List<WitSource>>();
            foreach (WitSource source in sources.OrderBy(source => source.Path, StringComparer.Ordinal))
            {
                string path = Normalize(source.Path);
                string? group = string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ? "" : GetGroup(root, path);
                if (group is not null)
                {
                    if (!groups.TryGetValue(group, out List<WitSource>? files))
                    {
                        groups.Add(group, files = new List<WitSource>());
                    }
                    files.Add(source);
                }
            }

            if (!groups.TryGetValue("", out List<WitSource>? mainFiles))
            {
                throw new WitSyntaxException($"'{root}' has no WIT files.", new WitSpan(new WitSource(root, ""), 0, 0));
            }
            WitPackage main = LoadGroup(mainFiles);
            foreach (string group in groups.Keys.Where(group => group.Length != 0).OrderBy(group => group, StringComparer.Ordinal))
            {
                LoadGroup(groups[group]);
            }
            return main;
        }

        // Loads the files of one package, and returns it.
        private WitPackage LoadGroup(List<WitSource> files)
        {
            WitPackage? main = null;
            foreach (WitSource file in files)
            {
                if (WitParser.ReadPackageName(file) is var (name, version, span))
                {
                    if (main is null)
                    {
                        main = AddPackage(name, version, span);
                    }
                    else if (main.Name != name || !Equals(main.Version, version))
                    {
                        throw new WitSyntaxException($"The other files of the directory are in the package '{main.Id}'.", span);
                    }
                }
            }

            WitPackage? first = main;
            foreach (WitSource file in files)
            {
                WitParser.Parse(file, (name, version, span) =>
                {
                    if (name is null)
                    {
                        return main ?? throw new WitSyntaxException("The file needs the name of its package, such as 'package example:shop;'.", span);
                    }
                    if (main is not null && main.Name == name && Equals(main.Version, version))
                    {
                        return main;
                    }
                    WitPackage nested = AddPackage(name, version, span);
                    first ??= nested;
                    return nested;
                });
            }
            return first ?? throw new WitSyntaxException("The file has no package.", new WitSpan(files[0], 0, 0));
        }

        private WitPackage AddPackage(string name, WitVersion? version, WitSpan span)
        {
            WitPackage package = new WitPackage(name, version);
            WitPackage? other = _packages.Find(other => other.Id == package.Id);
            if (other is not null)
            {
                throw new WitSyntaxException($"The package '{package.Id}' is also in '{_packageSpans[other].Source.Path}'.", span);
            }
            _packages.Add(package);
            _packageSpans.Add(package, span);
            return package;
        }

        private void RemoveGated(WitPackage package)
        {
            bool IsLeftOut(WitGate? gate) => gate is not null
                && ((gate.UnstableFeature is not null && !_features.Contains(gate.UnstableFeature))
                    || (gate.Since is not null && package.Version is not null && !package.Version.Includes(gate.Since)));
            void RemoveTypes(WitContainer container)
            {
                container.Types.RemoveAll(type => IsLeftOut(type.Gate));
                foreach (WitTypeDefinition type in container.Types)
                {
                    type.Functions.RemoveAll(function => IsLeftOut(function.Gate));
                }
            }
            void RemoveFromInterface(WitInterface item)
            {
                RemoveTypes(item);
                item.Functions.RemoveAll(function => IsLeftOut(function.Gate));
            }

            package.Interfaces.RemoveAll(item => IsLeftOut(item.Gate));
            package.Worlds.RemoveAll(item => IsLeftOut(item.Gate));
            package.Interfaces.ForEach(RemoveFromInterface);
            foreach (WitWorld world in package.Worlds)
            {
                RemoveTypes(world);
                world.Items.RemoveAll(item => IsLeftOut(item.Gate));
                world.Includes.RemoveAll(include => IsLeftOut(include.Gate));
                foreach (WitWorldItem item in world.Items)
                {
                    if (item.Interface is not null)
                    {
                        RemoveFromInterface(item.Interface);
                    }
                }
            }

            foreach (IGrouping<string, WitContainer> group in package.Interfaces.Concat<WitContainer>(package.Worlds).GroupBy(item => item.Name))
            {
                if (group.Skip(1).FirstOrDefault() is WitContainer second)
                {
                    throw new WitSyntaxException($"The package already has '{second.Name}'.", second.Span);
                }
            }
        }

        private WitWorld FindWorld(WitPackage main, string? name)
        {
            WitSpan span = _packageSpans[main];
            if (string.IsNullOrEmpty(name))
            {
                if (main.Worlds.Count == 1)
                {
                    return main.Worlds[0];
                }
                throw new WitSyntaxException(main.Worlds.Count == 0
                    ? $"The package '{main.Id}' has no world."
                    : $"The package '{main.Id}' has more than one world: set the metadata World to one of {string.Join(", ", main.Worlds.Select(world => $"'{world.Name}'"))}.", span);
            }

            int slash = name!.IndexOf('/');
            WitPackage? package = main;
            string worldName = name;
            if (slash >= 0)
            {
                int at = name.IndexOf('@');
                string? version = at < 0 ? null : name.Substring(at + 1);
                worldName = at < 0 ? name.Substring(slash + 1) : name.Substring(slash + 1, at - slash - 1);
                package = _packages.Find(other => other.Name == name.Substring(0, slash) && (version is null || other.Version?.Text == version));
            }
            return package?.Worlds.Find(world => world.Name == worldName)
                ?? throw new WitSyntaxException($"There is no world '{name}' in the package '{main.Id}'.", span);
        }

        private WitPackage FindPackage(WitPath path)
        {
            List<WitPackage> packages = _packages.FindAll(package => package.Name == path.PackageName && (path.Version is null || path.Version.Equals(package.Version)));
            if (packages.Count == 1)
            {
                return packages[0];
            }
            string id = path.PackageName + (path.Version is null ? "" : "@" + path.Version);
            throw new WitSyntaxException(packages.Count == 0
                ? $"There is no package '{id}'. Put it in the directory 'deps'."
                : $"There is more than one version of the package '{id}'.", path.Span);
        }

        private WitInterface FindInterface(WitPath path, WitContainer container)
        {
            WitPackage package = container.Package;
            if (path.PackageName is not null)
            {
                package = FindPackage(path);
            }
            else if (container.FileAliases.TryGetValue(path.Name, out WitPath? target))
            {
                path = target;
                package = target.PackageName is null ? package : FindPackage(target);
            }
            return package.Interfaces.Find(item => item.Name == path.Name)
                ?? throw new WitSyntaxException($"There is no interface '{path.Name}' in the package '{package.Id}'.", path.Span);
        }

        private WitWorld FindWorld(WitPath path, WitContainer container)
        {
            WitPackage package = container.Package;
            if (path.PackageName is not null)
            {
                package = FindPackage(path);
            }
            else if (container.FileAliases.TryGetValue(path.Name, out WitPath? target))
            {
                path = target;
                package = target.PackageName is null ? package : FindPackage(target);
            }
            return package.Worlds.Find(item => item.Name == path.Name)
                ?? throw new WitSyntaxException($"There is no world '{path.Name}' in the package '{package.Id}'.", path.Span);
        }

        // Finds the definitions of all names in an interface or a world.
        private void ResolveContainer(WitContainer container, HashSet<WitContainer>? active = null)
        {
            if (container.IsResolved)
            {
                return;
            }
            active ??= new HashSet<WitContainer>();
            if (!active.Add(container))
            {
                throw new WitSyntaxException($"'{container.Name}' uses its own types through another interface.", container.Span);
            }

            foreach (WitTypeDefinition type in container.Types)
            {
                if (type.Kind == WitDefinitionKind.Use)
                {
                    WitInterface source = FindInterface(type.UsePath!, container);
                    ResolveContainer(source, active);
                    type.Target = source.FindType(type.UseName!)
                        ?? throw new WitSyntaxException($"There is no type '{type.UseName}' in the interface '{source.Id}'.", type.Span);
                }
            }

            HashSet<string> names = new HashSet<string>();
            foreach (WitTypeDefinition type in container.Types)
            {
                AddName(names, type.Name, type.Span, container);
            }
            foreach (WitTypeDefinition type in container.Types)
            {
                if (type.Type is not null)
                {
                    ResolveType(type.Type, container);
                }
                foreach (WitMember member in type.Members)
                {
                    if (member.Type is not null)
                    {
                        ResolveType(member.Type, container);
                    }
                }
                foreach (WitFunction function in type.Functions)
                {
                    ResolveFunction(function, container);
                }
            }
            foreach (WitTypeDefinition type in container.Types)
            {
                CheckRecursion(type, new HashSet<WitTypeDefinition>());
            }
            if (container is WitInterface item)
            {
                foreach (WitFunction function in item.Functions)
                {
                    AddName(names, function.Name, function.Span, container);
                    ResolveFunction(function, container);
                }
            }
            else if (container is WitWorld world)
            {
                foreach (WitWorldItem worldItem in world.Items)
                {
                    if (worldItem.Function is not null)
                    {
                        ResolveFunction(worldItem.Function, container);
                    }
                    if (worldItem.Path is not null)
                    {
                        worldItem.Interface = FindInterface(worldItem.Path, container);
                    }
                    if (worldItem.Interface is not null)
                    {
                        ResolveContainer(worldItem.Interface, active);
                    }
                }
            }
            active.Remove(container);
            container.IsResolved = true;
        }

        private static void AddName(HashSet<string> names, string name, WitSpan span, WitContainer container)
        {
            if (!names.Add(name))
            {
                throw new WitSyntaxException($"'{container.Name}' already has '{name}'.", span);
            }
        }

        private static void ResolveFunction(WitFunction function, WitContainer container)
        {
            foreach (WitMember parameter in function.Parameters)
            {
                ResolveType(parameter.Type!, container);
            }
            if (function.Result is not null)
            {
                ResolveType(function.Result, container);
            }
        }

        private static void ResolveType(WitType type, WitContainer container)
        {
            if (type.Kind == WitTypeKind.Named)
            {
                type.Definition = container.FindType(type.Name!)
                    ?? throw new WitSyntaxException($"There is no type '{type.Name}' in '{container.Name}'.", type.Span);
                return;
            }
            foreach (WitType? argument in type.Arguments)
            {
                if (argument is not null)
                {
                    ResolveType(argument, container);
                }
            }
            if (type.Kind is WitTypeKind.Own or WitTypeKind.Borrow && GetDefinition(type.Arguments[0]!)?.Kind != WitDefinitionKind.Resource)
            {
                throw new WitSyntaxException($"'{type.Arguments[0]!.Name}' is not a resource.", type.Arguments[0]!.Span);
            }
        }

        private static void CheckRecursion(WitTypeDefinition definition, HashSet<WitTypeDefinition> active)
        {
            if (!active.Add(definition))
            {
                throw new WitSyntaxException($"The type '{definition.Name}' contains itself.", definition.Span);
            }
            void CheckType(WitType? type)
            {
                if (type?.Definition is not null)
                {
                    CheckRecursion(type.Definition, active);
                }
                else if (type is not null && type.Kind is not (WitTypeKind.Own or WitTypeKind.Borrow))
                {
                    foreach (WitType? argument in type.Arguments)
                    {
                        CheckType(argument);
                    }
                }
            }
            CheckType(definition.Type);
            definition.Members.ForEach(member => CheckType(member.Type));
            active.Remove(definition);
        }

        /// <summary>Returns the record, variant, enum, flags or resource that a name stands for, or null when it is another type.</summary>
        public static WitTypeDefinition? GetDefinition(WitType type)
        {
            WitTypeDefinition? definition = type.Definition;
            while (definition is not null)
            {
                switch (definition.Kind)
                {
                    case WitDefinitionKind.Use:
                        definition = definition.Target;
                        break;
                    case WitDefinitionKind.Alias:
                        if (definition.Type!.Kind != WitTypeKind.Named)
                        {
                            return null;
                        }
                        definition = definition.Type.Definition;
                        break;
                    default:
                        return definition;
                }
            }
            return null;
        }

        /// <summary>Returns the type that an alias stands for.</summary>
        public static WitType Unalias(WitType type)
        {
            WitTypeDefinition? definition = type.Kind == WitTypeKind.Named ? type.Definition : null;
            while (definition is not null)
            {
                if (definition.Kind == WitDefinitionKind.Use)
                {
                    definition = definition.Target;
                }
                else if (definition.Kind == WitDefinitionKind.Alias)
                {
                    type = definition.Type!;
                    definition = type.Definition;
                }
                else
                {
                    return new WitType(WitTypeKind.Named, type.Span) { Name = definition.Name, Definition = definition };
                }
            }
            return type;
        }

        /// <summary>The interfaces that an interface or world takes types from.</summary>
        public static IEnumerable<WitInterface> GetDependencies(IEnumerable<WitTypeDefinition> types) =>
            types.Where(type => type.Kind == WitDefinitionKind.Use).Select(type => (WitInterface)type.Target!.Container!).Distinct();

        private WitResolvedWorld ResolveWorld(WitWorld world)
        {
            WitResolvedWorld result = new WitResolvedWorld(world);
            AddWorld(world, new Dictionary<string, string>(), result, new HashSet<WitWorld>());

            HashSet<WitInterface> exports = new HashSet<WitInterface>(result.Items.Where(item => item.IsExport && item.Interface is not null).Select(item => item.Interface!));
            HashSet<WitInterface> imports = new HashSet<WitInterface>();
            void Import(WitInterface item)
            {
                if (imports.Contains(item))
                {
                    return;
                }
                foreach (WitInterface dependency in GetDependencies(item.Types))
                {
                    Import(dependency);
                }
                imports.Add(item);
                result.ImportedInterfaces.Add(item);
            }
            void Export(WitInterface item)
            {
                if (result.ExportedInterfaces.Contains(item))
                {
                    return;
                }
                // The types of an interface that the world exports as well are the exported ones. Others are imported.
                foreach (WitInterface dependency in GetDependencies(item.Types))
                {
                    if (exports.Contains(dependency))
                    {
                        Export(dependency);
                    }
                    else
                    {
                        Import(dependency);
                    }
                }
                result.ExportedInterfaces.Add(item);
            }

            foreach (WitInterface dependency in GetDependencies(result.Types))
            {
                Import(dependency);
            }
            foreach (WitWorldItem item in result.Items)
            {
                if (item.Function is not null)
                {
                    (item.IsExport ? result.ExportedFunctions : result.ImportedFunctions).Add(item.Function);
                }
                else if (!item.IsExport)
                {
                    Import(item.Interface!);
                }
            }
            foreach (WitWorldItem item in result.Items)
            {
                if (item.IsExport && item.Interface is not null)
                {
                    Export(item.Interface);
                }
            }
            return result;
        }

        private void AddWorld(WitWorld world, Dictionary<string, string> names, WitResolvedWorld result, HashSet<WitWorld> active)
        {
            if (!active.Add(world))
            {
                throw new WitSyntaxException($"The world '{world.Name}' includes itself.", world.Span);
            }
            ResolveContainer(world);

            foreach (WitTypeDefinition type in world.Types)
            {
                WitTypeDefinition? other = result.Types.Find(other => other.Name == type.Name);
                if (other is null)
                {
                    result.Types.Add(type);
                }
                else if (other != type && GetTarget(other) != GetTarget(type))
                {
                    throw new WitSyntaxException($"The world already has a type '{type.Name}'.", type.Span);
                }
            }
            foreach (WitWorldItem worldItem in world.Items)
            {
                WitWorldItem item = worldItem;
                string? name = item.Function?.Name ?? (item.Interface!.IsInline ? item.Interface.Name : null);
                if (name is not null && names.TryGetValue(name, out string? newName))
                {
                    item = Rename(item, newName, world);
                    name = newName;
                }

                WitWorldItem? other = result.Items.Find(other => other.IsExport == item.IsExport
                    && (name is null ? other.Interface == item.Interface : name == (other.Function?.Name ?? (other.Interface!.IsInline ? other.Interface.Name : null))));
                if (other is null)
                {
                    result.Items.Add(item);
                }
                else if (name is not null && other != item)
                {
                    throw new WitSyntaxException($"The world already {(item.IsExport ? "exports" : "imports")} '{name}'.", item.Span);
                }
            }
            foreach (WitInclude include in world.Includes)
            {
                AddWorld(FindWorld(include.Path, world), include.Names, result, active);
            }
            active.Remove(world);
        }

        private static WitTypeDefinition GetTarget(WitTypeDefinition type)
        {
            while (type.Target is not null)
            {
                type = type.Target;
            }
            return type;
        }

        private static WitWorldItem Rename(WitWorldItem item, string name, WitWorld world)
        {
            WitWorldItem result = new WitWorldItem(item.IsExport, item.Span) { Documentation = item.Documentation };
            if (item.Function is WitFunction function)
            {
                result.Function = new WitFunction(function.Kind, name, function.IsAsync, function.Parameters, function.Result, function.Span)
                {
                    Documentation = function.Documentation,
                };
            }
            else
            {
                WitInterface source = item.Interface!;
                WitInterface target = new WitInterface(name, world.Package, source.Span, isInline: true)
                {
                    Documentation = source.Documentation,
                    World = source.World,
                    IsResolved = true,
                };
                target.Types.AddRange(source.Types);
                target.Functions.AddRange(source.Functions);
                foreach (WitTypeDefinition type in target.Types)
                {
                    type.Container = target;
                }
                result.Interface = target;
            }
            return result;
        }
    }
}
