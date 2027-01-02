// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NativeAot.Interpreter
{
    /// <summary>The tables of ECMA-335 that the type system looks at. A token is the table in the top byte, then the row.</summary>
    internal enum Table
    {
        Module = 0x00, TypeRef = 0x01, TypeDef = 0x02, Field = 0x04, MethodDef = 0x06, InterfaceImpl = 0x09, MemberRef = 0x0A, Constant = 0x0B, CustomAttribute = 0x0C,
        ClassLayout = 0x0F, FieldLayout = 0x10, MethodImpl = 0x19, TypeSpec = 0x1B, FieldRva = 0x1D, Assembly = 0x20, AssemblyRef = 0x23, NestedClass = 0x29, GenericParam = 0x2A, MethodSpec = 0x2B,
    }

    /// <summary>The kinds of exception clauses, with the values of ECMA-335.</summary>
    internal enum ClauseKind { Catch = 0, Filter = 1, Finally = 2, Fault = 4 }

    /// <summary>An assembly file. "metadata.c" reads it, which has the numbers of the columns too.</summary>
    internal readonly unsafe struct Metadata
    {
        private readonly void* _native;

        public Metadata(byte[] image)
        {
            // It stays: the code, the constants and the strings are used where they are.
            byte* copy = (byte*)NativeMemory.Alloc((nuint)image.Length);
            image.CopyTo(new Span<byte>(copy, image.Length));
            _native = meta_open(copy, (uint)image.Length);
            if (_native == null)
            {
                NativeMemory.Free(copy);
                throw new BadImageFormatException();
            }
        }

        public void* Native => _native;
        public int Count(Table table) => (int)meta_rows(_native, (int)table);
        public int Get(Table table, int row, int column) => (int)meta_get_value(_native, (int)table, (uint)row, column);
        /// <summary>The value of a column that refers to one of several tables, as a token. Zero if it refers to nothing.</summary>
        public int Token(Table table, int row, int column) => (int)meta_token(_native, (int)table, (uint)row, column);
        public string String(Table table, int row, int column) => Marshal.PtrToStringUTF8((nint)meta_string(_native, (uint)Get(table, row, column)));
        public byte* Blob(Table table, int row, int column) => meta_blob(_native, (uint)Get(table, row, column), null);
        public string UserString(int token) => new string((char*)meta_user_string(_native, (uint)token & 0xFFFFFF, out uint length), 0, (int)length);
        public nint Address(int rva) => (nint)meta_address(_native, (uint)rva);

        /// <summary>The rows of a sorted table that have a value in a column.</summary>
        public Rows Find(Table table, int column, int value)
        {
            int first = (int)meta_find(_native, (int)table, column, (uint)value, out uint count);
            return new Rows(first, first + (int)count);
        }

        /// <summary>The rows of fields or methods of a type.</summary>
        public Rows MembersOf(int type, Table table)
        {
            int column = table == Table.Field ? 4 : 5;
            return new Rows(Get(Table.TypeDef, type, column), type == Count(Table.TypeDef) ? Count(table) + 1 : Get(Table.TypeDef, type + 1, column));
        }

        /// <summary>The type that a field or a method is in.</summary>
        public int OwnerOf(Table table, int row) => (int)meta_owner(_native, table == Table.Field ? 4 : 5, (uint)row);

        public int EnclosingType(int type)
        {
            Rows rows = Find(Table.NestedClass, 0, type);
            return rows.Count == 0 ? 0 : Get(Table.NestedClass, rows.First, 1);
        }

        public Rows AttributesOf(int type) => Find(Table.CustomAttribute, 0, type << 5 | 3);

        public static Table TableOf(int token) => (Table)(token >> 24);
        public static int RowOf(int token) => token & 0xFFFFFF;

        internal readonly struct Rows(int first, int end)
        {
            public int First => first;
            public int Count => end - first;
            public Enumerator GetEnumerator() => new Enumerator { Current = first - 1, End = end };
            internal struct Enumerator { public int Current { get; set; } public int End; public bool MoveNext() => ++Current < End; }
        }

        [DllImport("interploop"), SuppressGCTransition] private static extern void* meta_open(byte* image, uint length);
        [DllImport("interploop"), SuppressGCTransition] private static extern uint meta_rows(void* m, int table);
        [DllImport("interploop"), SuppressGCTransition] private static extern uint meta_get_value(void* m, int table, uint row, int column);
        [DllImport("interploop"), SuppressGCTransition] private static extern uint meta_token(void* m, int table, uint row, int column);
        [DllImport("interploop"), SuppressGCTransition] private static extern byte* meta_string(void* m, uint index);
        [DllImport("interploop"), SuppressGCTransition] private static extern byte* meta_blob(void* m, uint index, uint* length);
        [DllImport("interploop"), SuppressGCTransition] private static extern byte* meta_user_string(void* m, uint index, out uint length);
        [DllImport("interploop"), SuppressGCTransition] private static extern byte* meta_address(void* m, uint rva);
        [DllImport("interploop"), SuppressGCTransition] private static extern uint meta_find(void* m, int table, int column, uint value, out uint count);
        [DllImport("interploop"), SuppressGCTransition] private static extern uint meta_owner(void* m, int column, uint row);
    }

    internal struct MethodSignature
    {
        public int GenericParameterCount;
        public InterpType ReturnType;
        public InterpType[] ParameterTypes;
    }

    /// <summary>Reads the types of a signature.</summary>
    internal unsafe ref struct SignatureReader(LoadedAssembly assembly, GenericContext context, byte* at)
    {
        private static readonly List<InterpType> s_parameters = new();
        // By the number of the element type.
        private static readonly Type[] s_primitives = [null, typeof(void), typeof(bool), typeof(char), typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(int), typeof(uint),
            typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(string)];
        private byte* _at = at;

        public MethodSignature ReadMethod()
        {
            MethodSignature result = new();
            if ((*_at++ & 0x10) != 0)
                result.GenericParameterCount = ReadNumber();
            result.ParameterTypes = new InterpType[ReadNumber()];
            result.ReturnType = ReadType();
            for (int i = 0; i < result.ParameterTypes.Length; i++)
            {
                if (*_at == 0x41) // The arguments after this are those of "...".
                    _at++;
                result.ParameterTypes[i] = ReadType();
            }
            return result;
        }

        public InterpType ReadField()
        {
            _at++;
            return ReadType();
        }

        public InterpType[] ReadInstantiation()
        {
            _at++;
            return ReadTypes();
        }

        private InterpType[] ReadTypes()
        {
            InterpType[] types = new InterpType[ReadNumber()];
            for (int i = 0; i < types.Length; i++)
                types[i] = ReadType();
            return types;
        }

        public InterpType ReadType()
        {
            int code = *_at++;
            switch (code)
            {
                case 0x0F: return ReadType().MakePointer();
                case 0x10: return ReadType().MakeByRef();
                case 0x11 or 0x12: return ReadTypeToken();
                case 0x13: return Parameter(context.TypeArgs, 1000);
                case 0x14:
                {
                    InterpType element = ReadType();
                    int rank = ReadNumber();
                    for (int lists = 0; lists < 2; lists++) // The sizes and lower bounds, which C# does not use.
                        for (int count = ReadNumber(); count > 0; count--)
                            ReadNumber();
                    return element.MakeArray(-rank);
                }
                case 0x15:
                {
                    _at++;
                    InterpType definition = ReadTypeToken();
                    return definition.Instantiate(ReadTypes());
                }
                case 0x18: return InterpType.FromHost(typeof(nint));
                case 0x19: return InterpType.FromHost(typeof(nuint));
                case 0x1B:
                    ReadMethod();
                    return InterpType.FromHost(typeof(void)).MakePointer();
                case 0x1C: return InterpType.FromHost(typeof(object));
                case 0x1D: return ReadType().MakeArray(1);
                case 0x1E: return Parameter(context.MethodArgs, 0);
                case 0x1F or 0x20: // These only mark a signature, as "init" does. The app does not need to have them.
                    ReadNumber();
                    return ReadType();
                case 0x45: return ReadType();
            }
            if (code == 0 || code >= s_primitives.Length)
                throw new NotSupportedException($"The element type 0x{code:X}.");
            return InterpType.FromHost(s_primitives[code]);
        }

        private InterpType ReadTypeToken()
        {
            int value = ReadNumber();
            return assembly.ResolveType((value & 3) switch { 0 => 0x02000000, 1 => 0x01000000, _ => 0x1B000000 } | value >> 2, context);
        }

        private InterpType Parameter(InterpType[] args, int first)
        {
            int index = ReadNumber();
            return index < args?.Length ? args[index] : MethodParameter(first + index);
        }

        private int ReadNumber()
        {
            int first = *_at++;
            if ((first & 0x80) == 0)
                return first;
            if ((first & 0x40) == 0)
                return (first & 0x3F) << 8 | *_at++;
            int value = (first & 0x1F) << 24 | _at[0] << 16 | _at[1] << 8 | _at[2];
            _at += 3;
            return value;
        }

        /// <summary>
        /// Stands for a type parameter of a generic method that is not instantiated, or from 1000, of a type like that, as
        /// in "typeof(List&lt;&gt;)".
        /// </summary>
        public static InterpType MethodParameter(int index)
        {
            lock (InterpType.Lock)
            {
                while (s_parameters.Count <= index)
                    s_parameters.Add(InterpType.CreateParameter(s_parameters.Count));
                return s_parameters[index];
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
    }
}
