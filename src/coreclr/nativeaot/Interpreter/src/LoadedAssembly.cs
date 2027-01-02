// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;

namespace NativeAot.Interpreter
{
    /// <summary>
    /// An assembly that was loaded at run time. Its methods are interpreted, and its types can implement interfaces
    /// of the app and derive from classes of the app.
    /// </summary>
    public sealed unsafe class LoadedAssembly
    {
        private static readonly Dictionary<string, LoadedAssembly> s_assemblies = new();
        private static readonly Dictionary<string, Type> s_hostTypes = new();

        /// <summary>
        /// Generic types and methods for structs of loaded assemblies, which compiled generic code cannot use. Null if
        /// the app did not load it.
        /// </summary>
        internal static LoadedAssembly Library { get; private set; }

        internal readonly Metadata Metadata;
        internal NativeContext* NativeContext;
        private readonly InterpType[] _types;                   // By row.
        private readonly Dictionary<string, int> _typesByName = new();
        private readonly Dictionary<int, string> _strings = new();

        private LoadedAssembly(byte[] image)
        {
            Metadata = new Metadata(image);
            Name = Metadata.String(Table.Assembly, 1, 7);
            _types = new InterpType[Metadata.Count(Table.TypeDef) + 1];
            for (int row = 1; row < _types.Length; row++)
                _typesByName.TryAdd(GetDefinitionName(row), row);
        }

        public string Name { get; }

#if ALL_LOOPS
        /// <summary>Milliseconds in the translator, of those the part that looks for types and members, and methods.</summary>
        public static (double, double, long) TranslatorStatistics =>
            (NativeTranslator.s_total * 1000.0 / System.Diagnostics.Stopwatch.Frequency, NativeTranslator.s_resolve * 1000.0 / System.Diagnostics.Stopwatch.Frequency, NativeTranslator.s_methods);

        public static void SetLoop(int mode) => Interpreter.Fast.SetMode(mode);
#endif

        public static LoadedAssembly Load(byte[] image)
        {
            Interpreter.Fast.Initialize();
            LoadedAssembly assembly = new LoadedAssembly(image);
            lock (InterpType.Lock)
            {
                s_assemblies[assembly.Name] = assembly;
                if (assembly.Name == "NativeAot.Interpreter.Library")
                    Library = assembly;
            }
            return assembly;
        }

        /// <summary>Gets a type, which works with <see cref="Activator"/>-like methods here but has no reflection metadata.</summary>
        public Type GetType(string name) => FindType(name).RuntimeType;

        public object CreateInstance(string typeName)
        {
            InterpType type = FindType(typeName);
            type.Load();
            InterpMethod constructor = Array.Find(type.Methods, m => m.Name == ".ctor" && m.Parameters.Length == 0)
                ?? throw new MissingMethodException(typeName, ".ctor");
            object result = RuntimeAccess.NewObject(type.MethodTable);
            Interpreter.Invoke(constructor, result, null);
            return result;
        }

        /// <summary>Calls a static method through reflection-like boxing.</summary>
        public object Invoke(string typeName, string methodName, params object[] args) =>
            Interpreter.Invoke(FindMethod(typeName, methodName), null, args);

        /// <summary>Makes a delegate that compiled code can call.</summary>
        public T CreateDelegate<T>(string typeName, string methodName) where T : Delegate =>
            (T)Interpreter.CreateDelegate(InterpType.FromHost(typeof(T)), FindMethod(typeName, methodName), null);

        internal InterpMethod FindMethod(string typeName, string methodName)
        {
            InterpType type = FindType(typeName);
            type.Load();
            return Array.Find(type.Methods, m => m.Name == methodName) ?? throw new MissingMethodException(typeName, methodName);
        }

        internal InterpType FindTypeOrNull(string name) => _typesByName.TryGetValue(name, out int row) ? GetDefinition(row) : null;

        internal InterpType FindType(string name) =>
            _typesByName.TryGetValue(name, out int row) ? GetDefinition(row) : throw new TypeLoadException($"'{name}' is not in '{Name}'.");

        internal InterpType GetDefinition(int row)
        {
            lock (InterpType.Lock)
                return _types[row] ??= InterpType.CreateDefinition(this, row);
        }

        internal string GetDefinitionName(int row) => GetTypeName((int)Table.TypeDef << 24 | row);

        /// <summary>The name of the type of a token, which is a definition or a reference.</summary>
        internal string GetTypeName(int token)
        {
            Table table = Metadata.TableOf(token);
            int row = Metadata.RowOf(token), outer = 0;
            if (table == Table.TypeDef)
            {
                int enclosing = Metadata.EnclosingType(row);
                if (enclosing != 0)
                    outer = (int)Table.TypeDef << 24 | enclosing;
            }
            else
            {
                int scope = Metadata.Token(Table.TypeRef, row, 0);
                if (Metadata.TableOf(scope) == Table.TypeRef)
                    outer = scope;
            }
            string name = Metadata.String(table, row, 1);
            if (outer != 0)
                return GetTypeName(outer) + "+" + name;
            string space = Metadata.String(table, row, 2);
            return space.Length == 0 ? name : space + "." + name;
        }

        internal bool HasAttribute(int type, string name)
        {
            foreach (int row in Metadata.AttributesOf(type))
            {
                int constructor = Metadata.Token(Table.CustomAttribute, row, 1), index = Metadata.RowOf(constructor);
                int parent = Metadata.TableOf(constructor) == Table.MemberRef ? Metadata.Token(Table.MemberRef, index, 0) : (int)Table.TypeDef << 24 | Metadata.OwnerOf(Table.MethodDef, index);
                if (Metadata.TableOf(parent) is Table.TypeDef or Table.TypeRef && GetTypeName(parent) == name)
                    return true;
            }
            return false;
        }

        internal MethodSignature ReadMethodSignature(Table table, int row, GenericContext context) =>
            new SignatureReader(this, context, Metadata.Blob(table, row, table == Table.MemberRef ? 2 : 4)).ReadMethod();

        internal string GetString(int token)
        {
            lock (_strings)
            {
                if (!_strings.TryGetValue(token, out string value))
                    _strings.Add(token, value = string.Intern(Metadata.UserString(token)));
                return value;
            }
        }

        // ---- Tokens ----------------------------------------------------------------------------------------------

        internal InterpType ResolveType(int token, GenericContext context)
        {
            switch (Metadata.TableOf(token))
            {
                case Table.TypeDef:
                    return GetDefinition(Metadata.RowOf(token));
                case Table.TypeSpec:
                    return new SignatureReader(this, context, Metadata.Blob(Table.TypeSpec, Metadata.RowOf(token), 0)).ReadType();
            }

            string name = GetTypeName(token);
            int scope = token;
            while (Metadata.TableOf(scope) == Table.TypeRef)
                scope = Metadata.Token(Table.TypeRef, Metadata.RowOf(scope), 0);
            string assemblyName = Metadata.TableOf(scope) == Table.AssemblyRef ? Metadata.String(Table.AssemblyRef, Metadata.RowOf(scope), 6) : null;
            lock (InterpType.Lock)
            {
                if (assemblyName != null && s_assemblies.TryGetValue(assemblyName, out LoadedAssembly other))
                    return other.FindType(name);
            }
            return InterpType.FromHost(FindHostType(name, assemblyName));
        }

        internal static Type FindHostType(string name, string assemblyName, bool canFail = false)
        {
            string key = name + ", " + assemblyName;
            lock (s_hostTypes)
            {
                if (s_hostTypes.TryGetValue(key, out Type type))
                    return type;
                type = Type.GetType(key) ?? Type.GetType(name + ", System.Private.CoreLib");
                if (type == null)
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                        type ??= assembly.GetType(name);
                if (type == null && canFail)
                    return null;
                if (type == null)
                    throw new TypeLoadException($"The app does not have the type '{key}'. Keep it from being trimmed to use it from a loaded assembly.");
                s_hostTypes.Add(key, type);
                return type;
            }
        }

        /// <summary>Gets an <see cref="InterpMethod"/> or a <see cref="HostMethod"/>.</summary>
        internal object ResolveMethod(int token, GenericContext context)
        {
            int row = Metadata.RowOf(token);
            switch (Metadata.TableOf(token))
            {
                case Table.MethodSpec:
                {
                    int method = Metadata.Token(Table.MethodSpec, row, 0);
                    InterpType[] args = new SignatureReader(this, context, Metadata.Blob(Table.MethodSpec, row, 1)).ReadInstantiation();
                    if (AsyncCall.TryCreate(this, method, args, context) is AsyncCall async)
                        return async;
                    if (FindInLibrary(method, args) is InterpMethod replacement)
                        return replacement.Instantiate(args);
                    object generic = ResolveMethod(method, context);
                    if (generic is InterpMethod interpreted)
                        return interpreted.Instantiate(args);
                    return HostMethod.Instantiate((HostMethod)generic, args);
                }

                case Table.MethodDef:
                {
                    // A definition token only appears in its own type if that is not generic.
                    InterpType owner = GetDefinition(Metadata.OwnerOf(Table.MethodDef, row));
                    if (owner.IsDelegate && Metadata.String(Table.MethodDef, row, 3) == ".ctor")
                        return new DelegateConstructor { Type = owner };
                    owner.Load();
                    return owner.Methods[row - owner.Methods[0].Row];
                }

                case Table.MemberRef:
                {
                    string name = Metadata.String(Table.MemberRef, row, 1);
                    InterpType owner = ResolveType(Metadata.Token(Table.MemberRef, row, 0), context);
                    return owner.IsInterpreted ? FindInterpreted(owner, name, row) : FindHost(owner, name, row);
                }
            }
            throw new BadImageFormatException();
        }

        /// <summary>
        /// Finds the replacement of a generic method of the app, such as "Array.IndexOf", if it is used with a struct
        /// of a loaded assembly. The library has those in a class of the same name.
        /// </summary>
        private InterpMethod FindInLibrary(int method, InterpType[] args)
        {
            if (Library == null || Metadata.TableOf(method) != Table.MemberRef || !Array.Exists(args, a => a.IsLoadedStruct))
                return null;
            int row = Metadata.RowOf(method), parent = Metadata.Token(Table.MemberRef, row, 0);
            if (Metadata.TableOf(parent) != Table.TypeRef)
                return null;
            InterpType type = Library.FindTypeOrNull("NativeAot.Interpreter.Methods." + Metadata.String(Table.TypeRef, Metadata.RowOf(parent), 1));
            if (type == null)
                return null;
            type.Load();
            MethodSignature signature = ReadMethodSignature(Table.MemberRef, row, default);
            string name = Metadata.String(Table.MemberRef, row, 1);
            return Array.Find(type.Methods, m => m.Name == name && m.GenericArity == args.Length && m.ReturnType == signature.ReturnType && m.ParametersEqual(signature.ParameterTypes));
        }

        private object FindInterpreted(InterpType owner, string name, int row)
        {
            if (owner.IsDelegate && name == ".ctor")
                return new DelegateConstructor { Type = owner };
            MethodSignature signature = ReadMethodSignature(Table.MemberRef, row, owner.Context);
            for (InterpType type = owner; type != null; type = type.Base)
            {
                type.Load();
                foreach (InterpMethod method in type.Methods ?? Array.Empty<InterpMethod>())
                    if (method.Name == name && method.GenericArity == signature.GenericParameterCount && method.ReturnType == signature.ReturnType &&
                        method.ParametersEqual(signature.ParameterTypes))
                        return method;
            }
            throw new MissingMethodException(owner.FullName, name);
        }

        private object FindHost(InterpType owner, string name, int row)
        {
            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            MethodSignature signature = ReadMethodSignature(Table.MemberRef, row, owner.Erase().Context);

            if (owner.IsArray)
                return new ArrayMethod { Name = name, Type = owner };
            if (name == ".ctor" && owner.IsDelegate)
                return new DelegateConstructor { Type = owner };

            // A value type would need a box for a method of its base class, so there it has to be the method itself.
            for (Type type = owner.Host; type != null; type = owner.IsValueType ? null : type.BaseType)
            {
                foreach (MethodBase candidate in name == ".ctor" ? type.GetConstructors(Flags) : type.GetMember(name, MemberTypes.Method, Flags))
                {
                    if ((candidate.IsGenericMethodDefinition ? candidate.GetGenericArguments().Length : 0) != signature.GenericParameterCount)
                        continue;
                    ParameterInfo[] parameters = candidate.GetParameters();
                    if (parameters.Length != signature.ParameterTypes.Length)
                        continue;
                    bool matches = candidate is not MethodInfo method || SignatureReader.Matches(signature.ReturnType, method.ReturnType);
                    for (int i = 0; i < parameters.Length && matches; i++)
                        matches = SignatureReader.Matches(signature.ParameterTypes[i], parameters[i].ParameterType);
                    if (matches)
                        return HostMethod.Get(candidate, type == owner.Host ? owner : null);
                }
            }
            throw new MissingMethodException(
                $"The app does not have '{owner}.{name}({string.Join(", ", (object[])signature.ParameterTypes)})'. Keep it from being trimmed to use it from a loaded assembly.");
        }

        internal InterpField ResolveField(int token, GenericContext context)
        {
            int row = Metadata.RowOf(token);
            return Metadata.TableOf(token) == Table.Field
                ? GetDefinition(Metadata.OwnerOf(Table.Field, row)).FindField(Metadata.String(Table.Field, row, 1))
                : ResolveType(Metadata.Token(Table.MemberRef, row, 0), context).FindField(Metadata.String(Table.MemberRef, row, 1));
        }

        /// <summary>Whether a "ldtoken" is about a field.</summary>
        internal bool IsField(int token) => Metadata.TableOf(token) == Table.Field ||
            (Metadata.TableOf(token) == Table.MemberRef && *Metadata.Blob(Table.MemberRef, Metadata.RowOf(token), 2) == 6);
    }

    /// <summary>The methods that the runtime provides for multi-dimensional arrays.</summary>
    internal sealed class ArrayMethod
    {
        public string Name;
        public InterpType Type;
    }

    /// <summary>The constructor of a delegate, which the runtime provides, so there is no metadata for it.</summary>
    internal sealed class DelegateConstructor
    {
        public InterpType Type;
    }
}
