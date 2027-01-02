// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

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

        internal readonly MetadataReader Reader;
        internal readonly PEReader Image;
        internal readonly SignatureDecoder Signatures;
        private readonly Dictionary<TypeDefinitionHandle, InterpType> _types = new();
        private readonly Dictionary<string, TypeDefinitionHandle> _typesByName = new();
        private readonly Dictionary<int, string> _strings = new();

        private LoadedAssembly(byte[] image)
        {
            Image = new PEReader(ImmutableArray.Create(image));
            Reader = Image.GetMetadataReader();
            Signatures = new SignatureDecoder(this);
            Name = Reader.GetString(Reader.GetAssemblyDefinition().Name);
            foreach (TypeDefinitionHandle handle in Reader.TypeDefinitions)
                _typesByName.TryAdd(GetTypeName(handle), handle);
        }

        public string Name { get; }

#if ALL_LOOPS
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

        internal InterpType FindTypeOrNull(string name) => _typesByName.TryGetValue(name, out TypeDefinitionHandle handle) ? GetDefinition(handle) : null;

        internal InterpType FindType(string name) =>
            _typesByName.TryGetValue(name, out TypeDefinitionHandle handle) ? GetDefinition(handle) : throw new TypeLoadException($"'{name}' is not in '{Name}'.");

        internal InterpType GetDefinition(TypeDefinitionHandle handle)
        {
            lock (InterpType.Lock)
            {
                if (!_types.TryGetValue(handle, out InterpType type))
                    _types.Add(handle, type = InterpType.CreateDefinition(this, handle));
                return type;
            }
        }

        internal string GetTypeName(EntityHandle handle)
        {
            if (handle.Kind == HandleKind.TypeDefinition)
            {
                TypeDefinition definition = Reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                string name = Reader.GetString(definition.Name);
                if (definition.IsNested)
                    return GetTypeName(definition.GetDeclaringType()) + "+" + name;
                return definition.Namespace.IsNil ? name : Reader.GetString(definition.Namespace) + "." + name;
            }
            TypeReference reference = Reader.GetTypeReference((TypeReferenceHandle)handle);
            string refName = Reader.GetString(reference.Name);
            if (reference.ResolutionScope.Kind == HandleKind.TypeReference)
                return GetTypeName(reference.ResolutionScope) + "+" + refName;
            return reference.Namespace.IsNil ? refName : Reader.GetString(reference.Namespace) + "." + refName;
        }

        internal string GetAttributeTypeName(CustomAttributeHandle handle)
        {
            EntityHandle constructor = Reader.GetCustomAttribute(handle).Constructor;
            EntityHandle parent = constructor.Kind == HandleKind.MemberReference
                ? Reader.GetMemberReference((MemberReferenceHandle)constructor).Parent
                : Reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType();
            return parent.Kind == HandleKind.TypeSpecification ? "" : GetTypeName(parent);
        }

        internal nint GetRvaAddress(int rva) => (nint)Image.GetSectionData(rva).Pointer;

        internal string GetString(int token)
        {
            lock (_strings)
            {
                if (!_strings.TryGetValue(token, out string value))
                    _strings.Add(token, value = string.Intern(Reader.GetUserString(MetadataTokens.UserStringHandle(token & 0xFFFFFF))));
                return value;
            }
        }

        // ---- Tokens ----------------------------------------------------------------------------------------------

        internal InterpType ResolveType(EntityHandle handle, GenericContext context)
        {
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    return GetDefinition((TypeDefinitionHandle)handle);
                case HandleKind.TypeSpecification:
                    return Reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(Signatures, context);
            }

            string name = GetTypeName(handle);
            EntityHandle scope = handle;
            while (scope.Kind == HandleKind.TypeReference)
                scope = Reader.GetTypeReference((TypeReferenceHandle)scope).ResolutionScope;
            string assemblyName = scope.Kind == HandleKind.AssemblyReference
                ? Reader.GetString(Reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name) : null;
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
        internal object ResolveMethod(EntityHandle handle, GenericContext context)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodSpecification:
                {
                    MethodSpecification specification = Reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                    if (AsyncCall.TryCreate(this, specification, context) is AsyncCall async)
                        return async;
                    InterpType[] args = [.. specification.DecodeSignature(Signatures, context)];
                    if (FindInLibrary(specification.Method, args) is InterpMethod replacement)
                        return replacement.Instantiate(args);
                    object generic = ResolveMethod(specification.Method, context);
                    if (generic is InterpMethod interpreted)
                        return interpreted.Instantiate(args);
                    return HostMethod.Instantiate((HostMethod)generic, args);
                }

                case HandleKind.MethodDefinition:
                {
                    // A definition token only appears in its own type if that is not generic.
                    MethodDefinitionHandle definition = (MethodDefinitionHandle)handle;
                    InterpType owner = GetDefinition(Reader.GetMethodDefinition(definition).GetDeclaringType());
                    if (owner.IsDelegate && Reader.StringComparer.Equals(Reader.GetMethodDefinition(definition).Name, ".ctor"))
                        return new DelegateConstructor { Type = owner };
                    owner.Load();
                    return Array.Find(owner.Methods, m => m.Handle == definition);
                }

                case HandleKind.MemberReference:
                {
                    MemberReference reference = Reader.GetMemberReference((MemberReferenceHandle)handle);
                    string name = Reader.GetString(reference.Name);
                    InterpType owner = ResolveType(reference.Parent, context);
                    SignatureHeader header = Reader.GetBlobReader(reference.Signature).ReadSignatureHeader();
                    return owner.IsInterpreted
                        ? FindInterpreted(owner, name, reference)
                        : FindHost(owner, name, reference, header);
                }
            }
            throw new BadImageFormatException();
        }

        /// <summary>
        /// Finds the replacement of a generic method of the app, such as "Array.IndexOf", if it is used with a struct
        /// of a loaded assembly. The library has those in a class of the same name.
        /// </summary>
        private InterpMethod FindInLibrary(EntityHandle handle, InterpType[] args)
        {
            if (Library == null || handle.Kind != HandleKind.MemberReference || !Array.Exists(args, a => a.IsLoadedStruct))
                return null;
            MemberReference reference = Reader.GetMemberReference((MemberReferenceHandle)handle);
            if (reference.Parent.Kind != HandleKind.TypeReference)
                return null;
            string className = Reader.GetString(Reader.GetTypeReference((TypeReferenceHandle)reference.Parent).Name);
            InterpType type = Library.FindTypeOrNull("NativeAot.Interpreter.Methods." + className);
            if (type == null)
                return null;
            type.Load();
            MethodSignature<InterpType> signature = reference.DecodeMethodSignature(Signatures, default(GenericContext));
            string name = Reader.GetString(reference.Name);
            return Array.Find(type.Methods, m => m.Name == name && m.GenericArity == args.Length && m.ReturnType == signature.ReturnType &&
                signature.ParameterTypes.AsSpan().SequenceEqual(m.Parameters));
        }

        private object FindInterpreted(InterpType owner, string name, MemberReference reference)
        {
            if (owner.IsDelegate && name == ".ctor")
                return new DelegateConstructor { Type = owner };
            MethodSignature<InterpType> signature = reference.DecodeMethodSignature(Signatures, owner.Context);
            for (InterpType type = owner; type != null; type = type.Base)
            {
                type.Load();
                foreach (InterpMethod method in type.Methods ?? Array.Empty<InterpMethod>())
                    if (method.Name == name && method.GenericArity == signature.GenericParameterCount && method.ReturnType == signature.ReturnType &&
                        signature.ParameterTypes.AsSpan().SequenceEqual(method.Parameters))
                        return method;
            }
            throw new MissingMethodException(owner.FullName, name);
        }

        private object FindHost(InterpType owner, string name, MemberReference reference, SignatureHeader header)
        {
            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            MethodSignature<InterpType> signature = reference.DecodeMethodSignature(Signatures, owner.Erase().Context);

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
                    bool matches = candidate is not MethodInfo method || SignatureDecoder.Matches(signature.ReturnType, method.ReturnType);
                    for (int i = 0; i < parameters.Length && matches; i++)
                        matches = SignatureDecoder.Matches(signature.ParameterTypes[i], parameters[i].ParameterType);
                    if (matches)
                        return HostMethod.Get(candidate, type == owner.Host ? owner : null);
                }
            }
            throw new MissingMethodException(
                $"The app does not have '{owner}.{name}({string.Join(", ", signature.ParameterTypes)})'. Keep it from being trimmed to use it from a loaded assembly.");
        }

        internal InterpField ResolveField(EntityHandle handle, GenericContext context)
        {
            if (handle.Kind == HandleKind.FieldDefinition)
            {
                FieldDefinition definition = Reader.GetFieldDefinition((FieldDefinitionHandle)handle);
                return GetDefinition(definition.GetDeclaringType()).FindField(Reader.GetString(definition.Name));
            }
            MemberReference reference = Reader.GetMemberReference((MemberReferenceHandle)handle);
            return ResolveType(reference.Parent, context).FindField(Reader.GetString(reference.Name));
        }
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

    internal sealed class SignatureDecoder : ISignatureTypeProvider<InterpType, GenericContext>
    {
        private static readonly List<InterpType> s_methodParameters = new();
        private readonly LoadedAssembly _assembly;

        public SignatureDecoder(LoadedAssembly assembly) => _assembly = assembly;

        /// <summary>Stands for a type parameter of a generic method that is not instantiated.</summary>
        public static InterpType MethodParameter(int index)
        {
            lock (InterpType.Lock)
            {
                while (s_methodParameters.Count <= index)
                    s_methodParameters.Add(InterpType.CreateParameter(s_methodParameters.Count));
                return s_methodParameters[index];
            }
        }

        /// <summary>Compares a type with one from reflection, without making instantiations at run time.</summary>
        public static bool Matches(InterpType type, Type host)
        {
            if (type.IsGenericParameter)
                return host.IsGenericMethodParameter && type.ParameterIndex == host.GenericParameterPosition;
            if (host.IsGenericMethodParameter)
                return false;
            if (type.Element != null)
                return (type.Kind == Kind.ByRef ? host.IsByRef : type.IsPointer ? host.IsPointer : type.Rank == 1 ? host.IsSZArray : host.IsArray && host.GetArrayRank() == -type.Rank)
                    && Matches(type.Element, host.GetElementType());
            if (type.GenericDefinition != null)
            {
                if (!host.IsGenericType || !Matches(type.GenericDefinition, host.GetGenericTypeDefinition()))
                    return false;
                Type[] args = host.GetGenericArguments();
                for (int i = 0; i < args.Length; i++)
                    if (!Matches(type.Args[i], args[i]))
                        return false;
                return true;
            }
            return !host.HasElementType && type.Host == host;
        }

        public InterpType GetPrimitiveType(PrimitiveTypeCode code) => InterpType.FromHost(code switch
        {
            PrimitiveTypeCode.Void => typeof(void),
            PrimitiveTypeCode.Boolean => typeof(bool),
            PrimitiveTypeCode.Char => typeof(char),
            PrimitiveTypeCode.SByte => typeof(sbyte),
            PrimitiveTypeCode.Byte => typeof(byte),
            PrimitiveTypeCode.Int16 => typeof(short),
            PrimitiveTypeCode.UInt16 => typeof(ushort),
            PrimitiveTypeCode.Int32 => typeof(int),
            PrimitiveTypeCode.UInt32 => typeof(uint),
            PrimitiveTypeCode.Int64 => typeof(long),
            PrimitiveTypeCode.UInt64 => typeof(ulong),
            PrimitiveTypeCode.Single => typeof(float),
            PrimitiveTypeCode.Double => typeof(double),
            PrimitiveTypeCode.IntPtr => typeof(nint),
            PrimitiveTypeCode.UIntPtr => typeof(nuint),
            PrimitiveTypeCode.String => typeof(string),
            PrimitiveTypeCode.Object => typeof(object),
            _ => throw new NotSupportedException(code.ToString()),
        });

        public InterpType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => _assembly.GetDefinition(handle);
        public InterpType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            // These only mark a signature, as "init" does. The app does not need to have them.
            string name = _assembly.GetTypeName(handle);
            if (name.StartsWith("System.Runtime.CompilerServices.Is", StringComparison.Ordinal) && LoadedAssembly.FindHostType(name, null, canFail: true) == null)
                return InterpType.FromHost(typeof(void));
            return _assembly.ResolveType(handle, default);
        }

        public InterpType GetTypeFromSpecification(MetadataReader reader, GenericContext context, TypeSpecificationHandle handle, byte rawTypeKind) => _assembly.ResolveType(handle, context);
        public InterpType GetSZArrayType(InterpType element) => element.MakeArray(1);
        public InterpType GetArrayType(InterpType element, ArrayShape shape) => element.MakeArray(-shape.Rank);
        public InterpType GetByReferenceType(InterpType element) => element.MakeByRef();
        public InterpType GetPointerType(InterpType element) => element.MakePointer();
        public InterpType GetPinnedType(InterpType element) => element;
        public InterpType GetModifiedType(InterpType modifier, InterpType type, bool isRequired) => type;
        public InterpType GetFunctionPointerType(MethodSignature<InterpType> signature) => InterpType.FromHost(typeof(void)).MakePointer();
        public InterpType GetGenericInstantiation(InterpType type, ImmutableArray<InterpType> args) => type.Instantiate([.. args]);
        public InterpType GetGenericMethodParameter(GenericContext context, int index) =>
            index < context.MethodArgs.Length ? context.MethodArgs[index] : MethodParameter(index);
        public InterpType GetGenericTypeParameter(GenericContext context, int index) =>
            index < context.TypeArgs.Length ? context.TypeArgs[index] : TypeParameter(index);

        /// <summary>Stands for a type parameter of a generic type that is not instantiated, as in "typeof(List&lt;&gt;)".</summary>
        private static InterpType TypeParameter(int index) => MethodParameter(index + 1000);
    }
}
