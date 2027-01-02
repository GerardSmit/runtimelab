// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Writes an rd.xml file that keeps what plugins use from being trimmed, with the generic instantiations they need:
//   Keep <output> <plugin>... [-r <assembly of the app>...]

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;

SortedDictionary<string, SortedDictionary<string, (Type Type, Dictionary<string, MethodBase> Methods, bool All)>> keep = new(StringComparer.Ordinal);
HashSet<Assembly> plugins = new();
int references = Array.IndexOf(args, "-r") is >= 0 and int index ? index : args.Length;
foreach (string path in args[Math.Min(references + 1, args.Length)..])
    Assembly.LoadFrom(Path.GetFullPath(path));
foreach (string path in args[1..references])
    plugins.Add(Assembly.LoadFrom(Path.GetFullPath(path)));
foreach (Assembly plugin in plugins)
    Scan(plugin.ManifestModule, plugin.Location);

XElement root = new("Application");
foreach ((string assembly, var types) in keep)
{
    XElement assemblyElement = new("Assembly", new XAttribute("Name", assembly));
    foreach ((string name, var use) in types)
    {
        XElement typeElement = new("Type", new XAttribute("Name", name));
        if (use.All || use.Methods.Count == 0)
            typeElement.Add(new XAttribute("Dynamic", "Required All"));
        else
            foreach (MethodBase method in use.Methods.Values)
                typeElement.Add(new XElement("Method", new XAttribute("Name", method.Name),
                    method.GetParameters().Select(p => new XElement("Parameter", new XAttribute("Name", NameOf(p.ParameterType)))),
                    method.IsGenericMethod ? method.GetGenericArguments().Select(a => new XElement("GenericArgument", new XAttribute("Name", NameOf(a)))) : null));
        assemblyElement.Add(typeElement);
    }
    root.Add(assemblyElement);
}
new XDocument(new XElement("Directives", root)).Save(args[0]);

void Scan(Module module, string path)
{
    using PEReader image = new(File.OpenRead(path));
    MetadataReader reader = image.GetMetadataReader();

    // All classes share the code of generics, so "object" can stand for the type parameters of the plugin.
    Type[] objects = Enumerable.Repeat(typeof(object), 16).ToArray();
    for (TableIndex table = 0; table <= TableIndex.MethodSpec; table++)
    {
        if (table is not (TableIndex.TypeRef or TableIndex.TypeSpec or TableIndex.MemberRef or TableIndex.MethodSpec))
            continue;
        for (int row = 1; row <= reader.GetTableRowCount(table); row++)
        {
            int token = MetadataTokens.GetToken(MetadataTokens.Handle(table, row));
            try
            {
                if (table is TableIndex.TypeRef or TableIndex.TypeSpec)
                    Add(module.ResolveType(token, objects, objects), null);
                else
                    AddMember(module.ResolveMember(token, objects, objects)!);
            }
            catch (Exception e) when (e is ArgumentException or TypeLoadException or BadImageFormatException)
            {
                Console.WriteLine($"{table} {row}: {e.Message}");
            }
        }
    }
}

void AddMember(MemberInfo member)
{
    Type? type = member.DeclaringType;
    if (type == null || plugins.Contains(type.Assembly) || (member is MethodBase { IsGenericMethodDefinition: true }))
        return;
    if ((type = Erase(type)) == null || type.IsArray)
        return;
    if (member is not MethodBase method)
    {
        Add(type, null, all: true);
        return;
    }
    Type?[] methodArgs = method.IsGenericMethod ? Array.ConvertAll(method.GetGenericArguments(), Erase) : [];
    if (methodArgs.Contains(null))
        return;
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    foreach (MethodBase candidate in method is ConstructorInfo ? (MethodBase[])type.GetConstructors(Flags) : type.GetMethods(Flags))
        if (candidate.HasSameMetadataDefinitionAs(method))
            Add(type, candidate is MethodInfo generic && methodArgs.Length != 0 ? generic.MakeGenericMethod(methodArgs!) : candidate);
}

void Add(Type type, MethodBase? method, bool all = false)
{
    Type? erased = Erase(type);
    if (erased == null || plugins.Contains(erased.Assembly) || erased.IsGenericTypeDefinition || erased.IsGenericParameter)
        return;
    while (erased.HasElementType)
        erased = erased.GetElementType()!;
    if (erased == typeof(object) && method == null)
        return;
    string assembly = erased.Assembly.GetName().Name!, name = NameInAssembly(erased);
    if (!keep.TryGetValue(assembly, out var types))
        keep.Add(assembly, types = new(StringComparer.Ordinal));
    if (!types.TryGetValue(name, out var use))
        use = (erased, new(), erased.IsSubclassOf(typeof(Delegate)));
    use.All |= all;
    if (method != null)
        use.Methods[method.ToString()!] = method;
    types[name] = use;
}

// Replaces the classes of plugins. There cannot be compiled code for their structs.
Type? Erase(Type type)
{
    if (type.HasElementType)
        return Erase(type.GetElementType()!) is not Type element ? null
            : type.IsByRef ? element.MakeByRefType() : type.IsPointer ? element.MakePointerType()
            : type.IsSZArray ? element.MakeArrayType() : element.MakeArrayType(type.GetArrayRank());
    if (plugins.Contains(type.Assembly))
        return type.IsValueType ? null : typeof(object);
    if (!type.IsConstructedGenericType)
        return type;
    Type?[] typeArgs = Array.ConvertAll(type.GetGenericArguments(), Erase);
    return typeArgs.Contains(null) ? null : type.GetGenericTypeDefinition().MakeGenericType(typeArgs!);
}

string NameOf(Type type) => type.HasElementType
    ? NameOf(type.GetElementType()!) is string name && name.LastIndexOf(", ") is int at
        ? name[..at] + (type.IsByRef ? "&" : type.IsPointer ? "*" : type.IsSZArray ? "[]" : "[" + new string(',', type.GetArrayRank() - 1) + "]") + name[at..] : ""
    : NameInAssembly(type) + ", " + type.Assembly.GetName().Name;

string NameInAssembly(Type type) => !type.IsConstructedGenericType ? type.FullName!
    : type.GetGenericTypeDefinition().FullName + "[" + string.Join(",", type.GetGenericArguments().Select(a => "[" + NameOf(a) + "]")) + "]";
