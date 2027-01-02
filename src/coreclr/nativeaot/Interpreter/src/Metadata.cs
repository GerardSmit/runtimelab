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

        public int FindType(string name) => types_find(_native, name);
        public bool HasAttribute(int type, string name) => types_has_attribute(_native, (uint)type, name) != 0;

        /// <summary>The "Kind" of a definition, and whether it is an interface (0x100), an enum (0x200) or by-ref-like (0x400).</summary>
        public int Describe(int type) => types_describe(_native, (uint)type);

        public bool TryGetConstant(int field, out ulong value)
        {
            ulong result;
            bool found = types_constant(_native, (uint)field, &result) != 0;
            value = result;
            return found;
        }

        /// <summary>Sets the offsets of fields and where static ones are, and finds the GC words of the type.</summary>
        public int FindField(int type, Metadata from, int token) => types_field(_native, (uint)type, from._native, (uint)token);
        public void LayOut(int type, FieldPlace* fields, int count, FieldLayout* layout) => types_layout(_native, (uint)type, fields, count, layout);

        public static Table TableOf(int token) => (Table)(token >> 24);
        public static int RowOf(int token) => token & 0xFFFFFF;

        internal readonly struct Rows(int first, int end)
        {
            public int First => first;
            public int Count => end - first;
            public Enumerator GetEnumerator() => new Enumerator { Current = first - 1, End = end };
            internal struct Enumerator { public int Current { get; set; } public int End; public bool MoveNext() => ++Current < End; }
        }

        [DllImport("interploop"), SuppressGCTransition] private static extern int types_find(void* m, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport("interploop"), SuppressGCTransition] private static extern int types_has_attribute(void* m, uint type, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport("interploop"), SuppressGCTransition] private static extern int types_describe(void* m, uint type);
        [DllImport("interploop"), SuppressGCTransition] private static extern int types_constant(void* m, uint field, ulong* value);
        [DllImport("interploop"), SuppressGCTransition] private static extern int types_field(void* m, uint type, void* from, uint token);
        [DllImport("interploop"), SuppressGCTransition] private static extern void types_layout(void* m, uint type, FieldPlace* fields, int count, FieldLayout* layout);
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

    // Keep in sync with "signatures.c".
    internal unsafe struct FieldPlace { public int Row, Kind, Size, Align, Offset, StaticIndex, Rva, IsStatic; public byte* Map; public nint Address; public NativeType* Type; }
    internal unsafe struct FieldLayout { public int IsValue, Start, End, Align, Size, StaticRefs, BaseWords; public byte* BaseMap; public nint HostBase; public byte* Map; }

    internal struct MethodSignature
    {
        public int GenericParameterCount;
        public InterpType ReturnType;
        public InterpType[] ParameterTypes;
    }

    /// <summary>What C# does with the types of signatures, which "signatures.c" reads.</summary>
    internal static class SignatureReader
    {
        private static readonly List<InterpType> s_parameters = new();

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
