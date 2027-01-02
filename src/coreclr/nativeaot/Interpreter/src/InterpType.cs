// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NativeAot.Interpreter
{
    /// <summary>How a value is stored in memory. On the evaluation stack, small integers are widened to I4.</summary>
    internal enum Kind : byte { Void, I1, U1, I2, U2, I4, U4, I8, U8, I, U, R4, R8, Ref, ByRef, Struct }

    internal sealed unsafe class InterpField
    {
        public string Name;
        public InterpType Owner, Type;
        public bool IsStatic;
        public int Offset;          // Instance fields: from the start of the object, or of the value for value types.
        public FieldInfo Host;      // Fields of compiled types.
        public nint StaticAddress;  // Static fields without references.
        public int StaticIndex;     // Static fields with references: the index in "InterpType.StaticRefs".
        public int Rva;
        public NativeField* Native;
    }

    /// <summary>
    /// A type as the interpreter sees it: one that was compiled into the app ("Host") or one from a loaded assembly.
    /// Types are interned, so they can be compared by reference.
    /// </summary>
    internal sealed unsafe class InterpType
    {
        private static readonly Dictionary<Type, InterpType> s_hostDefinitions = new();
        private static readonly Dictionary<(InterpType, string), InterpType> s_derived = new();
        private static readonly Dictionary<nint, InterpType> s_byMethodTable = new();
        private static int s_nextId;

        private readonly int _id = ++s_nextId;
        public int Id => _id;
        private Type _host;
        private nint _methodTable;
        public NativeType* Native;              // What the translator in C knows about it.

        public LoadedAssembly Assembly;         // Null for compiled types.
        public int Definition;                  // The row.
        public InterpType GenericDefinition;    // Null unless this is an instantiation.
        public InterpType[] Args = Array.Empty<InterpType>();
        public InterpType Element;              // Arrays, pointers and byrefs.
        public int Rank;                        // 0 unless this is an array.
        public Kind Kind;
        public int ParameterIndex;
        public bool IsByRefLike, IsEnum, IsInterface, IsPointer, IsGenericParameter;

        // Filled by "Load".
        private volatile bool _loaded;
        private bool _loading;
        private nint _unfinishedTable;          // The method table while the type loads.
        private InterpType _base;
        private int _size, _align;
        private bool[] _gcMap;                  // Value types: which pointer-sized words hold references.
        public int UnalignedEnd;                // Classes: the end of the last field.
        public InterpField[] Fields;
        public InterpMethod[] Methods;
        public InterpType[] Interfaces;         // All of them, including the inherited ones.
        public object[] StaticRefs;
        public InterpMethod Cctor;
        public volatile bool CctorDone;
        private bool _cctorRunning;
        private readonly object _cctorLock = new();
        private int _cctorThread;
        public InterpMethod[] VTable;                                   // The virtual methods of interpreted classes.
        public Dictionary<nint, InterpMethod> Stubs;                    // Which method each of the compiled stubs runs.
        private readonly Dictionary<object, InterpMethod> _dispatch = new();

        public static object Lock => s_derived;

        public bool IsInterpreted => (GenericDefinition ?? this).Assembly != null;
        public bool IsValueType => Kind is not (Kind.Ref or Kind.ByRef or Kind.Void) && !IsPointer;
        public bool IsArray => Rank != 0;
        public bool IsNullable => GenericDefinition?._host == typeof(Nullable<>);
        public bool IsDelegate => Kind == Kind.Ref && Base?.FullName == "System.MulticastDelegate";

        // ---- Creation -------------------------------------------------------------------------------------------

        public static InterpType FromHost(Type type)
        {
            if (type.IsByRef)
                return FromHost(type.GetElementType()).MakeByRef();
            if (type.IsPointer)
                return FromHost(type.GetElementType()).MakePointer();
            if (type.IsSZArray)
                return FromHost(type.GetElementType()).MakeArray(1);
            if (type.IsArray)
                return FromHost(type.GetElementType()).MakeArray(-type.GetArrayRank());
            lock (Lock)
            {
                if (type.IsConstructedGenericType)
                {
                    Type[] args = type.GetGenericArguments();
                    return FromHost(type.GetGenericTypeDefinition()).Instantiate(Array.ConvertAll(args, FromHost));
                }
                if (s_hostDefinitions.TryGetValue(type, out InterpType result))
                    return result;
                if (!type.IsGenericParameter && !type.IsGenericTypeDefinition &&
                    s_byMethodTable.TryGetValue(type.TypeHandle.Value, out result))
                {
                    return result;
                }

                result = new InterpType { _host = type, IsInterface = type.IsInterface, IsGenericParameter = type.IsGenericParameter };
                if (!type.IsGenericParameter)
                {
                    result.IsEnum = type.IsEnum;
                    result.IsByRefLike = type.IsByRefLike;
                    result.IsPointer = type.IsFunctionPointer;
                }
                result.Kind = KindOfHost(type);
                s_hostDefinitions.Add(type, result);
                return result;
            }
        }

        /// <summary>The same for the signature of a method in a generic type, which can use the type parameters.</summary>
        public static InterpType FromHost(Type type, InterpType[] args)
        {
            if (args.Length == 0 || !type.ContainsGenericParameters)
                return FromHost(type);
            if (type.IsGenericTypeParameter)
                return args[type.GenericParameterPosition];
            if (type.IsByRef)
                return FromHost(type.GetElementType(), args).MakeByRef();
            if (type.IsPointer)
                return FromHost(type.GetElementType(), args).MakePointer();
            if (type.IsArray)
                return FromHost(type.GetElementType(), args).MakeArray(type.IsSZArray ? 1 : -type.GetArrayRank());
            if (type.IsGenericType)
                return FromHost(type.GetGenericTypeDefinition()).Instantiate(Array.ConvertAll(type.GetGenericArguments(), a => FromHost(a, args)));
            return FromHost(type);
        }

        public static InterpType CreateParameter(int index) =>
            new InterpType { _host = typeof(object), Kind = Kind.Ref, IsGenericParameter = true, ParameterIndex = index };

        private static Kind KindOfHost(Type type)
        {
            if (type.IsGenericParameter)
                return Kind.Ref;
            if (type.IsFunctionPointer)
                return Kind.I;
            if (type == typeof(void))
                return Kind.Void;
            if (!type.IsValueType)
                return Kind.Ref;
            if (type == typeof(nint))
                return Kind.I;
            if (type == typeof(nuint))
                return Kind.U;
            return Type.GetTypeCode(type) switch
            {
                TypeCode.Boolean or TypeCode.Byte => Kind.U1,
                TypeCode.SByte => Kind.I1,
                TypeCode.Int16 => Kind.I2,
                TypeCode.UInt16 or TypeCode.Char => Kind.U2,
                TypeCode.Int32 => Kind.I4,
                TypeCode.UInt32 => Kind.U4,
                TypeCode.Int64 => Kind.I8,
                TypeCode.UInt64 => Kind.U8,
                TypeCode.Single => Kind.R4,
                TypeCode.Double => Kind.R8,
                _ => Kind.Struct,
            };
        }

        public static InterpType FromMethodTable(nint methodTable)
        {
            lock (Lock)
            {
                if (s_byMethodTable.TryGetValue(methodTable, out InterpType result))
                    return result;
            }
            nint from = RuntimeAccess.Decompose(methodTable, out int rank, out nint[] args);
            InterpType type = rank != 0 ? FromMethodTable(from).MakeArray(rank)
                : args != null ? FromMethodTable(from).Instantiate(Array.ConvertAll(args, FromMethodTable))
                : FromHost(Type.GetTypeFromHandle(RuntimeTypeHandle.FromIntPtr(methodTable)));
            lock (Lock)
                s_byMethodTable[methodTable] = type;
            return type;
        }

        public static InterpType OfObject(object o) => FromMethodTable(RuntimeAccess.MethodTableOf(o));

        public static InterpType CreateDefinition(LoadedAssembly assembly, int row)
        {
            Metadata metadata = assembly.Metadata;
            InterpType type = new InterpType { Assembly = assembly, Definition = row, Kind = Kind.Ref };
            type.IsInterface = ((TypeAttributes)metadata.Get(Table.TypeDef, row, 0) & TypeAttributes.Interface) != 0;
            int parent = metadata.Token(Table.TypeDef, row, 3);
            string baseName = parent == 0 || Metadata.TableOf(parent) == Table.TypeSpec ? null : assembly.GetTypeName(parent);
            if (baseName == "System.ValueType")
            {
                type.Kind = Kind.Struct;
                type.IsByRefLike = assembly.HasAttribute(row, "System.Runtime.CompilerServices.IsByRefLikeAttribute");
            }
            else if (baseName == "System.Enum")
            {
                type.IsEnum = true;
                foreach (int field in metadata.MembersOf(row, Table.Field))
                    if (((FieldAttributes)metadata.Get(Table.Field, field, 0) & FieldAttributes.Static) == 0)
                        type.Kind = new SignatureReader(assembly, default, metadata.Blob(Table.Field, field, 2)).ReadField().Kind;
            }
            return type;
        }

        private static InterpType Derive(InterpType from, string key, Func<InterpType> create)
        {
            lock (Lock)
            {
                if (!s_derived.TryGetValue((from, key), out InterpType result))
                    s_derived.Add((from, key), result = create());
                return result;
            }
        }

        public InterpType MakeByRef() => Derive(this, "&", () => new InterpType { Element = this, Kind = Kind.ByRef });
        public InterpType MakePointer() => Derive(this, "*", () => new InterpType { Element = this, Kind = Kind.I, IsPointer = true });

        /// <summary>A rank of 1 is a normal array, a negative rank a multi-dimensional one.</summary>
        public InterpType MakeArray(int rank) =>
            Derive(this, "[" + rank, () => new InterpType { Element = this, Kind = Kind.Ref, Rank = rank });

        public InterpType Instantiate(InterpType[] args)
        {
            if (args.Length == 0)
                return this;
            if (LoadedAssembly.Library is LoadedAssembly library)
            {
                // The library is for structs of loaded assemblies, and only for those: otherwise the app could not see
                // the objects. The compiler does the same in "PluginRootProvider.Redirect".
                bool needsLibrary = Array.Exists(args, a => a.IsLoadedStruct);
                if (needsLibrary && !IsInterpreted && _host != null)
                {
                    if (library.FindTypeOrNull(_host.FullName) is InterpType same)
                        return same.Instantiate(args);
                }
                else if (!needsLibrary && Assembly == library && LoadedAssembly.FindHostType(library.GetDefinitionName(Definition), null, canFail: true) is Type host)
                {
                    return FromHost(host).Instantiate(args);
                }
            }
            string key = "<";
            foreach (InterpType arg in args)
                key += arg._id + ",";
            return Derive(this, key, () => new InterpType
            {
                GenericDefinition = this, Args = args, Kind = Kind, IsInterface = IsInterface, IsByRefLike = IsByRefLike, IsEnum = IsEnum,
            });
        }

        // ---- The type in the runtime -----------------------------------------------------------------------------

        /// <summary>The reflection type. This creates the type in the runtime if it is not there yet.</summary>
        public Type Host
        {
            get
            {
                if (_host != null)
                    return _host;
                if (!IsInterpreted && !IsKnownToReflection)
                    return _host = Erase().Host;
                if (Element != null)
                    return _host = Kind == Kind.ByRef ? Element.Host.MakeByRefType()
                        : IsPointer ? Element.Host.MakePointerType()
                        : Rank == 1 ? Element.Host.MakeArrayType() : Element.Host.MakeArrayType(-Rank);
                if (!IsInterpreted)
                    return _host = GenericDefinition.Host.MakeGenericType(Array.ConvertAll(Args, a => a.Host));
                return _host = Type.GetTypeFromHandle(RuntimeTypeHandle.FromIntPtr(MethodTable));
            }
        }

        /// <summary>False if the type is interpreted or refers to an interpreted type. Reflection has no names for those.</summary>
        public bool IsKnownToReflection => !IsInterpreted && (Element == null || Element.IsKnownToReflection) && Array.TrueForAll(Args, a => a.IsKnownToReflection);

        /// <summary>
        /// Replaces the interpreted classes among the type arguments by "object". All reference types share the code
        /// of generic methods, so this is the type to ask for the code.
        /// </summary>
        public InterpType Erase()
        {
            if (IsKnownToReflection)
                return this;
            if (IsInterpreted)
                return !IsValueType ? FromHost(typeof(object)) : throw new NotSupportedException(
                    $"Compiled generic code cannot use '{this}' as a type argument, because it is a value type from a loaded assembly.");
            if (Element != null)
                return Kind == Kind.ByRef ? Element.Erase().MakeByRef() : IsPointer ? Element.Erase().MakePointer() : Element.Erase().MakeArray(Rank);
            return GenericDefinition.Instantiate(Array.ConvertAll(Args, a => a.Erase()));
        }

        /// <summary>A struct of a loaded assembly, or something made of one.</summary>
        public bool IsLoadedStruct => IsInterpreted && IsValueType || Element?.IsLoadedStruct == true || Array.Exists(Args, a => a.IsLoadedStruct);

        private bool HasInterpretedStructArgument => Array.Exists(Args, a => a.IsInterpreted ? a.IsValueType : a.HasInterpretedStructArgument);

        /// <summary>The type object that the code of the app sees.</summary>
        public Type RuntimeType => IsKnownToReflection ? Host : Type.GetTypeFromHandle(RuntimeTypeHandle.FromIntPtr(MethodTable));

        public nint MethodTable
        {
            get
            {
                if (_methodTable == 0)
                {
                    if (IsKnownToReflection)
                        _methodTable = Host.TypeHandle.Value;
                    else if (!IsInterpreted)
                    {
                        nint table = Rank == 1 && Element.IsInterpreted && Element.IsValueType ? MethodTableBuilder.CreateArray(Element)
                            : IsArray ? RuntimeAccess.MakeArray(Element.MethodTable, Rank)
                            : Element != null ? Element.Host.MakePointerType().TypeHandle.Value
                            : RuntimeAccess.Instantiate(GenericDefinition.MethodTable, Array.ConvertAll(Args, a => a.MethodTable));
                        if (table == 0)
                            throw new TypeLoadException($"The app has no code for '{this}'. Keep a similar type to use it from a loaded assembly.");
                        _methodTable = table;
                    }
                    else
                    {
                        lock (Lock)
                        {
                            Load();
                            if (_methodTable == 0)
                                return _unfinishedTable;
                        }
                    }
                }
                return _methodTable;
            }
        }

        public int Size
        {
            get
            {
                switch (Kind)
                {
                    case Kind.I1 or Kind.U1: return 1;
                    case Kind.I2 or Kind.U2: return 2;
                    case Kind.I4 or Kind.U4 or Kind.R4: return 4;
                    case Kind.I8 or Kind.U8 or Kind.R8: return 8;
                    case Kind.Struct: Load(); return _size;
                    case Kind.Void: return 0;
                    default: return IntPtr.Size;
                }
            }
        }

        public int Align { get { if (Kind == Kind.Struct) { Load(); return _align; } return Size; } }

        public bool[] GCMap { get { Load(); return _gcMap; } }

        public bool ContainsReferences => Kind == Kind.Ref || (Kind == Kind.Struct && GCMap != null);

        /// <summary>The number or reference that a struct consists of, or null if there is more in it.</summary>
        public InterpType OnlyField
        {
            get
            {
                InterpType only = null;
                if (!IsInterpreted)
                {
                    if (Size > 8)
                        return null;
                    foreach (FieldInfo host in Host.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (only != null)
                            return null;
                        only = FromHost(host.FieldType);
                    }
                }
                else
                {
                    foreach (InterpField own in AllFields)
                    {
                        if (own.IsStatic)
                            continue;
                        if (only != null)
                            return null;
                        only = own.Type;
                    }
                }
                if (only == null || only.Size != Size)
                    return null;
                return only.Kind == Kind.Struct ? only.OnlyField : only;
            }
        }

        public bool IsPassedByReference => Kind == Kind.Struct && (_passedByReference ??= OnlyField == null);
        private bool? _passedByReference;

        public InterpType Base { get { Load(); return _base; } }

        public InterpField[] AllFields { get { Load(); return Fields; } }

        public GenericContext Context => new GenericContext(Args, Array.Empty<InterpType>());

        public string FullName =>
            GenericDefinition != null ? GenericDefinition.FullName + "[" + string.Join(",", Array.ConvertAll(Args, a => a.FullName)) + "]"
            : Element != null ? Element.FullName + (Kind == Kind.ByRef ? "&" : IsPointer ? "*" : "[]")
            : Assembly != null ? Assembly.GetDefinitionName(Definition) : _host.FullName ?? _host.Name;

        public override string ToString() => FullName;

        // ---- Loading ---------------------------------------------------------------------------------------------

        public void Load()
        {
            if (_loaded)
                return;
            lock (Lock)
            {
                // A type can be used in its own fields, methods and interfaces.
                if (_loaded || _loading)
                    return;
                _loading = true;
                try
                {
                    if (!IsInterpreted)
                        LoadHost();
                    else
                        LoadInterpreted();
                    _loaded = true;
                }
                finally
                {
                    _loading = false;
                }
            }
        }

        private void LoadHost()
        {
            Type host = Host;
            if (host.BaseType != null)
                _base = FromHost(host.BaseType);
            Interfaces = Array.Empty<InterpType>();
            Fields = Array.Empty<InterpField>();
            if (Kind == Kind.Struct)
            {
                MethodTableView view = new MethodTableView(MethodTable);
                _size = view.ValueTypeSize;
                _gcMap = view.ReadValueGCMap(_size);
                _align = _gcMap != null ? IntPtr.Size : Math.Min(8, _size & -_size);
                if (view.RequiresAlign8)
                    _align = 8;
            }
            else if (Kind == Kind.Ref && !IsInterface)
            {
                UnalignedEnd = host == typeof(object) ? IntPtr.Size : new MethodTableView(MethodTable).BaseSize - IntPtr.Size;
            }
        }

        private void LoadInterpreted()
        {
            LoadedAssembly assembly = (GenericDefinition ?? this).Assembly;
            Metadata metadata = assembly.Metadata;
            Definition = (GenericDefinition ?? this).Definition;
            GenericContext context = Context;

            int parent = metadata.Token(Table.TypeDef, Definition, 3);
            if (parent != 0)
                _base = assembly.ResolveType(parent, context);
            _base?.Load();

            LayOutFields(assembly, context);

            Metadata.Rows rows = metadata.MembersOf(Definition, Table.MethodDef);
            InterpMethod[] methods = new InterpMethod[rows.Count];
            foreach (int row in rows)
                methods[row - rows.First] = new InterpMethod(this, row);
            Methods = methods;
            Cctor = Array.Find(Methods, m => m.Name == ".cctor");
            CctorDone = Cctor == null;
            VTable = Array.Empty<InterpMethod>();
            if (!IsInterface)
                AssignVirtuals();

            // For "class Foo : IComparable<Foo>", the runtime has to know "Foo" before the interface can be created.
            if (!IsByRefLike)
            {
                _unfinishedTable = MethodTableBuilder.Reserve(this, VTable.Length, CountInterfaces());
                s_byMethodTable.Add(_unfinishedTable, this);
            }
            List<InterpType> interfaces = new();
            if (_base?.IsInterpreted == true)
                interfaces.AddRange(_base.Interfaces);
            foreach (int row in metadata.Find(Table.InterfaceImpl, 0, Definition))
                AddInterface(interfaces, assembly.ResolveType(metadata.Token(Table.InterfaceImpl, row, 1), context));
            Interfaces = interfaces.ToArray();
            if (!IsByRefLike)
            {
                MethodTableBuilder.Complete(this, _unfinishedTable);
                _methodTable = _unfinishedTable;
                DescribeToReflection(assembly);
            }
        }

        private void DescribeToReflection(LoadedAssembly assembly)
        {
            Metadata metadata = assembly.Metadata;
            List<string> names = new();
            List<object> values = new();
            bool isFlags = false;
            if (IsEnum)
            {
                foreach (int field in metadata.MembersOf(Definition, Table.Field))
                {
                    if (((FieldAttributes)metadata.Get(Table.Field, field, 0) & FieldAttributes.Literal) == 0)
                        continue;
                    // The runtime wants the values as unsigned numbers.
                    byte* value = metadata.Blob(Table.Constant, metadata.Find(Table.Constant, 1, field << 2).First, 2);
                    names.Add(metadata.String(Table.Field, field, 1));
                    values.Add(Size switch
                    {
                        1 => *value, 2 => Unsafe.ReadUnaligned<ushort>(value), 4 => Unsafe.ReadUnaligned<uint>(value), _ => (object)Unsafe.ReadUnaligned<ulong>(value),
                    });
                }
                isFlags = assembly.HasAttribute(Definition, "System.FlagsAttribute");
            }
            Type declaringType = null;
            if (Args.Length == 0 && metadata.EnclosingType(Definition) is int enclosing and not 0)
            {
                InterpType declaring = assembly.GetDefinition(enclosing);
                if (!declaring._loading)
                    declaringType = declaring.RuntimeType;
            }
            string space = metadata.String(Table.TypeDef, Definition, 2);
            RuntimeAccess.SetTypeInfo(_methodTable, metadata.String(Table.TypeDef, Definition, 1), space.Length == 0 ? null : space, FullName, assembly.Name,
                (TypeAttributes)metadata.Get(Table.TypeDef, Definition, 0), declaringType, IsByRefLike, names.ToArray(), values.ToArray(), isFlags);
        }

        // An upper limit for the number of interfaces, without loading them.
        private int CountInterfaces()
        {
            if (!IsInterpreted)
                return (GenericDefinition ?? this).Host.GetInterfaces().Length;
            LoadedAssembly assembly = (GenericDefinition ?? this).Assembly;
            int count = _base?.Interfaces?.Length ?? 0;
            foreach (int row in assembly.Metadata.Find(Table.InterfaceImpl, 0, (GenericDefinition ?? this).Definition))
                count += 1 + assembly.ResolveType(assembly.Metadata.Token(Table.InterfaceImpl, row, 1), Context).CountInterfaces();
            return count;
        }

        private static void AddInterface(List<InterpType> list, InterpType type)
        {
            // Compiled code cannot use an interface like "IEquatable<PluginStruct>", so the runtime need not know about it.
            if (list.Contains(type) || (!type.IsInterpreted && type.HasInterpretedStructArgument))
                return;
            list.Add(type);
            type.Load();
            if (type.IsInterpreted)
            {
                foreach (InterpType inherited in type.Interfaces)
                    AddInterface(list, inherited);
            }
            else
            {
                foreach (Type inherited in (type.GenericDefinition ?? type).Host.GetInterfaces())
                    AddInterface(list, FromHost(inherited, type.Args));
            }
        }

        private void LayOutFields(LoadedAssembly assembly, GenericContext context)
        {
            Metadata metadata = assembly.Metadata;
            Metadata.Rows layout = metadata.Find(Table.ClassLayout, 2, Definition);
            int pack = layout.Count == 0 ? 0 : metadata.Get(Table.ClassLayout, layout.First, 0), minimumSize = layout.Count == 0 ? 0 : metadata.Get(Table.ClassLayout, layout.First, 1);
            bool isExplicit = ((TypeAttributes)metadata.Get(Table.TypeDef, Definition, 0) & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;
            if (pack == 0)
                pack = 8;

            // The fields of classes start after the base class, whose first word is the method table.
            bool isValueType = IsValueType;
            int start = isValueType ? 0 : _base?.UnalignedEnd ?? IntPtr.Size;
            int end = start, align = 1;
            List<InterpField> fields = new();
            List<int> references = new();
            int staticRefs = 0;

            foreach (int row in metadata.MembersOf(Definition, Table.Field))
            {
                FieldAttributes attributes = (FieldAttributes)metadata.Get(Table.Field, row, 0);
                if ((attributes & FieldAttributes.Literal) != 0)
                    continue;
                InterpField field = new InterpField
                {
                    Name = metadata.String(Table.Field, row, 1),
                    Owner = this,
                    Type = new SignatureReader(assembly, context, metadata.Blob(Table.Field, row, 2)).ReadField(),
                    IsStatic = (attributes & FieldAttributes.Static) != 0,
                    Rva = (attributes & FieldAttributes.HasFieldRVA) == 0 ? 0 : metadata.Get(Table.FieldRva, metadata.Find(Table.FieldRva, 1, row).First, 0),
                };
                fields.Add(field);
                if (field.IsStatic)
                {
                    if (field.Rva != 0)
                        field.StaticAddress = metadata.Address(field.Rva);
                    else if (field.Type.Kind is Kind.Ref or Kind.Struct)
                        field.StaticIndex = staticRefs++;
                    else
                        field.StaticAddress = (nint)NativeMemory.AllocZeroed(8);
                    continue;
                }

                int size = field.Type.Size;
                int fieldAlign = Math.Max(1, Math.Min(pack, field.Type.Align));
                if (isExplicit)
                {
                    field.Offset = start + metadata.Get(Table.FieldLayout, metadata.Find(Table.FieldLayout, 1, row).First, 0);
                }
                else
                {
                    field.Offset = end = (end + fieldAlign - 1) & -fieldAlign;
                }
                end = Math.Max(end, field.Offset + size);
                align = Math.Max(align, fieldAlign);
                if (field.Type.Kind == Kind.Ref)
                    references.Add(field.Offset);
                else if (field.Type.Kind == Kind.Struct && field.Type.GCMap is bool[] map)
                    for (int i = 0; i < map.Length; i++)
                        if (map[i])
                            references.Add(field.Offset + i * IntPtr.Size);
            }

            Fields = fields.ToArray();
            StaticRefs = GC.AllocateArray<object>(staticRefs, pinned: true); // The bytecode has the addresses of the fields.
            UnalignedEnd = end;
            if (isValueType)
            {
                _align = align;
                _size = Math.Max(Math.Max(1, minimumSize), (end + align - 1) & -align);
                if (references.Count != 0)
                {
                    _gcMap = new bool[_size / IntPtr.Size];
                    foreach (int offset in references)
                        _gcMap[offset / IntPtr.Size] = true;
                }
            }
            else
            {
                _gcMap = new bool[(end + IntPtr.Size - 1) / IntPtr.Size];
                if (_base != null && _base.Assembly == null && _base.GenericDefinition?.Assembly == null)
                    new MethodTableView(_base.MethodTable).ReadObjectGCMap(_gcMap);
                else if (_base?._gcMap is bool[] baseMap)
                    Array.Copy(baseMap, _gcMap, baseMap.Length);
                foreach (int offset in references)
                    _gcMap[offset / IntPtr.Size] = true;
                _align = align;
            }
        }

        // ---- Virtual methods -------------------------------------------------------------------------------------

        /// <summary>
        /// Gives the virtual methods a slot in "VTable". That one is for calls from interpreted code. The vtable
        /// for compiled code only has the methods it knows about; see "MethodTableBuilder".
        /// </summary>
        private void AssignVirtuals()
        {
            List<InterpMethod> table = new(_base?.VTable ?? Array.Empty<InterpMethod>());
            foreach (InterpMethod method in Methods)
            {
                if (!method.IsVirtual || method.IsStatic)
                    continue;
                int slot = -1;
                if (!method.IsNewSlot)
                    for (int i = table.Count - 1; i >= 0 && slot < 0; i--)
                        if (table[i].Name == method.Name && table[i].SignatureEquals(method))
                            slot = i;
                method.IsOverride = slot < 0 && !method.IsNewSlot;
                if (slot < 0)
                {
                    slot = table.Count;
                    table.Add(method);
                }
                else
                {
                    method.IsOverride = table[slot].IsOverride;
                    table[slot] = method;
                }
                method.Slot = slot;
            }
            VTable = table.ToArray();
        }

        /// <summary>Finds what a virtual or interface call of "declared" runs for this type; null for compiled code.</summary>
        public InterpMethod FindOverride(InterpMethod declared)
        {
            if (!declared.Owner.IsInterface)
                return VTable == null ? null : VTable[declared.Slot];
            lock (_dispatch)
            {
                if (!_dispatch.TryGetValue(declared, out InterpMethod result))
                {
                    result = FindImplementation(declared.Owner, declared.Name, declared.Parameters, declared.ReturnType, declared);
                    if (result == null && !declared.IsAbstract)
                        result = declared;
                    _dispatch.Add(declared, result);
                }
                return result;
            }
        }

        /// <summary>The same for a virtual method that was compiled into the app.</summary>
        public InterpMethod FindOverride(HostMethod declared)
        {
            lock (_dispatch)
            {
                if (!_dispatch.TryGetValue(declared, out InterpMethod result))
                {
                    result = declared.Owner.IsInterface
                        ? FindImplementation(declared.Owner, declared.Method.Name, declared.Parameters, declared.ReturnType, declared)
                        : FindHostOverride(declared.Method.Name, declared.Parameters);
                    _dispatch.Add(declared, result);
                }
                return result;
            }
        }

        private InterpMethod FindHostOverride(string name, InterpType[] parameters)
        {
            foreach (InterpMethod method in VTable)
                if (method.IsOverride && method.Name == name && method.ParametersEqual(parameters))
                    return method;
            return null;
        }

        public InterpMethod FindImplementation(InterpType interfaceType, string name, InterpType[] parameters, InterpType returnType, object declaration)
        {
            for (InterpType type = this; type?.IsInterpreted == true; type = type.Base)
            {
                type.Load();

                // "void IFoo.Bar()" is private and says what it implements.
                LoadedAssembly assembly = (type.GenericDefinition ?? type).Assembly;
                foreach (int row in assembly.Metadata.Find(Table.MethodImpl, 0, type.Definition))
                {
                    int body = assembly.Metadata.Token(Table.MethodImpl, row, 1);
                    object target = assembly.ResolveMethod(assembly.Metadata.Token(Table.MethodImpl, row, 2), type.Context);
                    if (target == declaration)
                        return VirtualBodyOf(Array.Find(type.Methods, m => m.Row == Metadata.RowOf(body))); // It is a method of this type.
                }
                foreach (InterpMethod method in type.Methods)
                    if (method.IsVirtual && !method.IsStatic && method.IsPublic && method.Name == name &&
                        method.ReturnType == returnType && method.ParametersEqual(parameters))
                        return VirtualBodyOf(method);
            }
            return null;
        }

        private InterpMethod VirtualBodyOf(InterpMethod method) => method.Slot < VTable.Length ? VTable[method.Slot] : method;

        // ---- Static constructors ---------------------------------------------------------------------------------

        public void RunCctor()
        {
            Load();
            if (CctorDone)
                return;
            lock (_cctorLock)
            {
                // The thread that runs the constructor can use the type already.
                if (CctorDone || (_cctorRunning && _cctorThread == Environment.CurrentManagedThreadId))
                    return;
                _cctorRunning = true;
                _cctorThread = Environment.CurrentManagedThreadId;
                try
                {
                    Interpreter.Invoke(Cctor, null, null);
                }
                catch (Exception e)
                {
                    throw new TypeInitializationException(FullName, e);
                }
                finally
                {
                    _cctorRunning = false;
                }
                CctorDone = true;
                if (Native != null)
                    Native->Flags |= NativeTypeFlags.CctorDone;
            }
        }

        public void InitializeStaticStructs()
        {
            foreach (InterpField field in Fields)
                if (field.IsStatic && field.Rva == 0 && field.Type.Kind == Kind.Struct && StaticRefs[field.StaticIndex] == null)
                    StaticRefs[field.StaticIndex] = RuntimeAccess.NewObject(field.Type.MethodTable);
        }

        public InterpField FindField(string name)
        {
            Load();
            foreach (InterpField field in Fields)
                if (field.Name == name)
                    return field;
            if (IsInterpreted)
                return _base?.FindField(name);

            Type declaring = Host;
            FieldInfo host = declaring.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                ?? throw new MissingFieldException(FullName, name);
            InterpField result = new InterpField { Name = name, Owner = this, Host = host, IsStatic = host.IsStatic, Type = FromHost(host.FieldType) };
            if (!host.IsStatic)
                result.Offset = RuntimeAccess.FieldOffset(host) + (IsValueType ? 0 : IntPtr.Size);
            return result;
        }
    }
}
