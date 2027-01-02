// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;

namespace NativeAot.Interpreter
{
    /// <summary>Reads a NativeAOT method table. Keep in sync with "Internal.Runtime.MethodTable".</summary>
    internal readonly unsafe struct MethodTableView
    {
        public const uint IsDynamic = 0x00080000, HasFinalizer = 0x00100000;
        public const int ElementTypeShift = 26;

        [StructLayout(LayoutKind.Sequential)]
        public struct Header
        {
            public uint Flags;
            public uint BaseSize;
            public nint Related;
            public ushort VtableSlots;
            public ushort Interfaces;
            public uint HashCode;
        }

        private readonly Header* _header;

        public MethodTableView(nint methodTable) => _header = (Header*)methodTable;

        public Header* Raw => _header;
        public int BaseSize => (int)_header->BaseSize;
        public nint* Vtable => (nint*)(_header + 1);
    }

    /// <summary>
    /// Makes the method table of an interpreted type, in native memory. The GC, casts and interface dispatch then
    /// treat its objects like all others, so compiled code can use them without knowing about the interpreter.
    /// </summary>
    internal static unsafe class MethodTableBuilder
    {
        private static uint s_nextHashCode = 0x5A17C0DE;

        /// <summary>
        /// Allocates the method table, with what other types need to know to refer to this one. The layout of the
        /// type is known here, but its interfaces are not.
        /// </summary>
        public static nint Reserve(InterpType type, int methods, int interfaces)
        {
            bool isValueType = type.IsValueType;
            MethodTableView parent = ParentOf(type);
            int payload = isValueType ? type.Size : type.UnalignedEnd - IntPtr.Size;
            int alignedPayload = (payload + IntPtr.Size - 1) & -IntPtr.Size;
            int baseSize = Math.Max(3 * IntPtr.Size, 2 * IntPtr.Size + alignedPayload);

            uint flags = MethodTableView.IsDynamic;
            flags |= ElementType(type) << MethodTableView.ElementTypeShift;
            if (isValueType)
                flags |= (uint)(baseSize - 2 * IntPtr.Size - payload) << 5;
            if (type.Align > IntPtr.Size && !type.IsInterface)
                flags |= 0x1000;
            if ((parent.Raw->Flags & MethodTableView.HasFinalizer) != 0)
                throw new NotSupportedException($"'{type}' has a base class with a finalizer, which the interpreter does not support yet.");

            MethodTableView.Header header = new()
            {
                Flags = flags,
                BaseSize = (uint)baseSize,
                Related = type.Base == null ? 0 : type.Base.MethodTable,
                HashCode = s_nextHashCode += 0x9E3779B1,
            };
            bool hasMap = type.Kind is Kind.Ref or Kind.Struct;
            return types_reserve(ObjectTable, &header, hasMap ? type.GCMap : null, hasMap ? type.GCWords : 0, isValueType ? IntPtr.Size : 0, parent.Raw->VtableSlots + methods + interfaces);
        }

        /// <summary>Adds the vtable and the interfaces.</summary>
        public static void Complete(InterpType type, nint table)
        {
            MethodTableView view = new MethodTableView(table);
            MethodTableView parent = ParentOf(type);

            // The vtable: that of the base class, and a slot for each method that compiled code can call through an interface.
            List<nint> vtable = new();
            List<ushort> dispatchMap = new(); // The interface, its slot and the slot of the type, for each entry.
            if (!type.IsInterface)
            {
                for (int i = 0; i < parent.Raw->VtableSlots; i++)
                    vtable.Add(parent.Vtable[i]);
                type.Stubs = type.Base?.Stubs != null ? new(type.Base.Stubs) : new();
                OverrideHostMethods(type, vtable);
                ImplementHostInterfaces(type, vtable, dispatchMap);
            }

            nint* interfaces = stackalloc nint[type.Interfaces.Length];
            for (int i = 0; i < type.Interfaces.Length; i++)
                interfaces[i] = type.Interfaces[i].MethodTable;
            fixed (nint* slots = CollectionsMarshal.AsSpan(vtable))
            fixed (ushort* entries = CollectionsMarshal.AsSpan(dispatchMap))
                types_complete(table, ObjectTable, slots, checked((ushort)vtable.Count), interfaces, checked((ushort)type.Interfaces.Length), entries, dispatchMap.Count / 3);
        }

        /// <summary>
        /// Makes the type of an array of interpreted value types. The app has no template for it. It does not have the
        /// generic interfaces: see "Interpreter.HasLibraryInterface".
        /// </summary>
        public static nint CreateArray(InterpType element)
        {
            if (element.Size > ushort.MaxValue)
                throw new TypeLoadException($"'{element}' is too large for an array.");
            // An array of pointers has no generic interfaces either.
            MethodTableView template = new MethodTableView(RuntimeAccess.MethodTableOf(new void*[1]));
            MethodTableView.Header header = new() { Flags = (uint)element.Size, Related = element.MethodTable, HashCode = s_nextHashCode += 0x9E3779B1 };
            bool hasMap = element.Kind == Kind.Struct;
            return types_array(ObjectTable, (nint)template.Raw, &header, hasMap ? element.GCMap : null, hasMap ? element.GCWords : 0);
        }

        private static nint ObjectTable => typeof(object).TypeHandle.Value;

        [DllImport("interploop"), SuppressGCTransition]
        private static extern nint types_reserve(nint objectTable, MethodTableView.Header* header, byte* map, int length, int skip, int slots);
        [DllImport("interploop"), SuppressGCTransition]
        private static extern void types_complete(nint table, nint objectTable, nint* vtable, int vtableSlots, nint* interfaces, int count, ushort* dispatch, int entries);
        [DllImport("interploop"), SuppressGCTransition]
        private static extern nint types_array(nint objectTable, nint pattern, MethodTableView.Header* header, byte* map, int length);

        private static MethodTableView ParentOf(InterpType type) =>
            new MethodTableView(type.Base == null ? typeof(object).TypeHandle.Value : type.Base.MethodTable);

        private static uint ElementType(InterpType type) => type.IsInterface ? 0x15u : type.Kind switch
        {
            Kind.Ref => 0x14,
            Kind.Struct => 0x10,
            Kind.U1 => 0x05,
            Kind.I1 => 0x04,
            Kind.I2 => 0x06,
            Kind.U2 => 0x07,
            Kind.I4 => 0x08,
            Kind.U4 => 0x09,
            Kind.I8 => 0x0A,
            Kind.U8 => 0x0B,
            _ => 0x10,
        };

        private static void OverrideHostMethods(InterpType type, List<nint> vtable)
        {
            InterpType host = type.Base;
            while (host.IsInterpreted)
                host = host.Base;

            // C matches by name and parameters. Reflection is only asked about the names that can be overrides.
            NativeMemberCallbacks callbacks = NativeMemberCallbacks.Get();
            List<nint> declared = new();
            Dictionary<nint, HostMethod> methods = new();
            for (; host != null; host = host.Base)
            {
                declared.Clear();
                foreach (MethodInfo candidate in host.Host.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (!candidate.IsVirtual || candidate.IsGenericMethod || members_can_override(type.Members, candidate.Name) == 0)
                        continue;
                    HostMethod match = HostMethod.Get(candidate, candidate.DeclaringType == host.Host ? host : null);
                    NativeTarget* target = NativeTranslator.Get(match);
                    declared.Add((nint)target);
                    methods[(nint)target] = match;
                }
                if (declared.Count == 0)
                    continue;
                fixed (nint* targets = CollectionsMarshal.AsSpan(declared))
                    members_override_level(type.Members, targets, declared.Count, &callbacks);
                NativeMemberCallbacks.Check();
            }

            for (int i = 0; i < type.Members->Count; i++)
            {
                NativeTarget* method = type.Members->Methods + i;
                // Without a slot, nothing in the app calls this method.
                if (method->Overrides != null && methods[(nint)method->Overrides] is { IsCallable: true, VirtualSlot: >= 0 } match)
                    vtable[match.VirtualSlot] = StubTable.Allocate(type, InterpType.MethodOf(method));
            }
        }

        [DllImport("interploop"), SuppressGCTransition]
        private static extern int members_can_override(NativeMembers* type, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport("interploop")]
        private static extern void members_override_level(NativeMembers* type, nint* declared, int count, NativeMemberCallbacks* callbacks);

        private static void ImplementHostInterfaces(InterpType type, List<nint> vtable, List<ushort> dispatchMap)
        {
            Dictionary<InterpMethod, int> slots = new();
            for (int i = 0; i < type.Interfaces.Length; i++)
            {
                InterpType interfaceType = type.Interfaces[i];
                if (interfaceType.IsInterpreted)
                    continue;
                foreach (MethodInfo declaration in interfaceType.Host.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (declaration.IsGenericMethod)
                        continue;
                    HostMethod declared = HostMethod.Get(declaration, interfaceType);
                    if (!declared.IsCallable || declared.VirtualSlot < 0)
                        continue;
                    InterpMethod implementation = type.FindOverride(declared);
                    if (implementation == null)
                    {
                        if (declaration.IsAbstract && (type.Base == null || !RuntimeAccess.IsAssignable(interfaceType.MethodTable, type.Base.MethodTable)))
                            throw new TypeLoadException($"'{type}' does not implement '{interfaceType}.{declaration.Name}'.");
                        continue;
                    }
                    if (!slots.TryGetValue(implementation, out int slot))
                    {
                        slots.Add(implementation, slot = vtable.Count);
                        vtable.Add(StubTable.Allocate(type, implementation));
                    }
                    dispatchMap.Add(checked((ushort)i));
                    dispatchMap.Add(checked((ushort)declared.VirtualSlot));
                    dispatchMap.Add(checked((ushort)slot));
                }
            }
        }
    }
}
