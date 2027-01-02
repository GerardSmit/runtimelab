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
        public const uint HasDispatchMap = 0x00040000, IsDynamic = 0x00080000, HasFinalizer = 0x00100000, HasPointers = 0x01000000;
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
        public nint* InterfaceMap => Vtable + _header->VtableSlots;
        public nint* Fields => InterfaceMap + _header->Interfaces;
        public bool RequiresAlign8 => ((int)_header->Flags >= 0) && (_header->Flags & 0x1000) != 0;

        public int ValueTypeSize => BaseSize - 2 * IntPtr.Size - (int)((_header->Flags & 0xE0) >> 5);

        /// <summary>The first field. Method tables from the compiler have 32-bit relative pointers on some 64-bit targets.</summary>
        public nint TypeManager
        {
            get
            {
                if (IntPtr.Size == 4 || (_header->Flags & IsDynamic) != 0)
                    return *Fields;
                int* relative = (int*)Fields;
                return (nint)relative + *relative;
            }
        }

        /// <summary>The second field of types that were made at run time.</summary>
        public nint DynamicWritableData => Fields[1];

        public void ReadObjectGCMap(bool[] map)
        {
            if ((_header->Flags & HasPointers) == 0)
                return;
            nint* descriptor = (nint*)_header - 1;
            nint series = *descriptor;
            for (nint i = 0; i < series; i++)
            {
                nint offset = *--descriptor;
                nint size = *--descriptor + BaseSize;
                for (nint word = offset / IntPtr.Size; word < (offset + size) / IntPtr.Size; word++)
                    map[word] = true;
            }
        }

        public bool[] ReadValueGCMap(int size)
        {
            if ((_header->Flags & HasPointers) == 0)
                return null;
            bool[] map = new bool[BaseSize / IntPtr.Size];
            ReadObjectGCMap(map);
            return map.AsSpan(1, (size + IntPtr.Size - 1) / IntPtr.Size).ToArray();
        }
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

            List<(int Offset, int Size)> series = GetSeries(type, isValueType);
            if (series.Count != 0)
                flags |= MethodTableView.HasPointers;

            int descriptorSize = series.Count == 0 ? 0 : (1 + 2 * series.Count) * IntPtr.Size;
            int tableSize = sizeof(MethodTableView.Header) + IntPtr.Size * (parent.Raw->VtableSlots + methods + interfaces + 6);
            byte* memory = (byte*)NativeMemory.AlignedAlloc((nuint)(descriptorSize + 8 + tableSize), 16);
            NativeMemory.Clear(memory, (nuint)(descriptorSize + 8 + tableSize));
            nint result = (nint)(memory + ((descriptorSize + 7) & ~7));
            MethodTableView view = new MethodTableView(result);

            *view.Raw = new MethodTableView.Header
            {
                Flags = flags,
                BaseSize = (uint)baseSize,
                Related = type.Base == null ? 0 : type.Base.MethodTable,
                HashCode = s_nextHashCode += 0x9E3779B1,
            };
            WriteFields(view, (nint)NativeMemory.AllocZeroed(8), 0);

            nint* descriptor = (nint*)result;
            if (series.Count != 0)
            {
                *--descriptor = series.Count;
                for (int i = series.Count - 1; i >= 0; i--)
                {
                    *--descriptor = series[i].Offset;
                    *--descriptor = series[i].Size - baseSize;
                }
            }
            return result;
        }

        /// <summary>Adds the vtable and the interfaces.</summary>
        public static void Complete(InterpType type, nint table)
        {
            MethodTableView view = new MethodTableView(table);
            MethodTableView parent = ParentOf(type);

            // The vtable: that of the base class, and a slot for each method that compiled code can call through an interface.
            List<nint> vtable = new();
            List<(int Interface, int InterfaceSlot, int Slot)> dispatchMap = new();
            if (!type.IsInterface)
            {
                for (int i = 0; i < parent.Raw->VtableSlots; i++)
                    vtable.Add(parent.Vtable[i]);
                type.Stubs = type.Base?.Stubs != null ? new(type.Base.Stubs) : new();
                OverrideHostMethods(type, vtable);
                ImplementHostInterfaces(type, vtable, dispatchMap);
            }

            // The fields move, because they come after the vtable and the interfaces.
            nint writableData = view.Fields[1];
            view.Raw->VtableSlots = checked((ushort)vtable.Count);
            view.Raw->Interfaces = checked((ushort)type.Interfaces.Length);
            if (dispatchMap.Count != 0)
                view.Raw->Flags |= MethodTableView.HasDispatchMap;
            for (int i = 0; i < vtable.Count; i++)
                view.Vtable[i] = vtable[i];
            for (int i = 0; i < type.Interfaces.Length; i++)
                view.InterfaceMap[i] = type.Interfaces[i].MethodTable;
            WriteFields(view, writableData, dispatchMap.Count == 0 ? 0 : CreateDispatchMap(dispatchMap));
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
            List<(int Skip, int Count)> runs = new(); // The words without references, then those with them.
            if (element.Kind == Kind.Struct && element.GCMap is bool[] map)
            {
                for (int i = 0; i < map.Length;)
                {
                    int start = i;
                    while (i < map.Length && !map[i])
                        i++;
                    int first = i;
                    while (i < map.Length && map[i])
                        i++;
                    runs.Add((first - start, i - first));
                }
            }
            int leading = 0;
            if (runs.Count != 0)
            {
                leading = runs[0].Skip;
                int trailing = runs[^1].Count == 0 ? runs[^1].Skip : 0;
                if (trailing != 0)
                    runs.RemoveAt(runs.Count - 1);
                // The GC goes over the elements without a break, so what comes after the last reference is the end of
                // one element and the start of the next.
                for (int i = 0; i < runs.Count; i++)
                    runs[i] = (i + 1 < runs.Count ? runs[i + 1].Skip : trailing + leading, runs[i].Count);
            }

            int descriptorSize = runs.Count == 0 ? 0 : (2 + runs.Count) * IntPtr.Size;
            int vtableSlots = template.Raw->VtableSlots, interfaces = template.Raw->Interfaces;
            int size = ((descriptorSize + 7) & ~7) + sizeof(MethodTableView.Header) + IntPtr.Size * (vtableSlots + interfaces + 6);
            byte* memory = (byte*)NativeMemory.AlignedAlloc((nuint)size, 16);
            NativeMemory.Clear(memory, (nuint)size);
            nint result = (nint)(memory + ((descriptorSize + 7) & ~7));
            MethodTableView view = new MethodTableView(result);
            *view.Raw = *template.Raw;
            view.Raw->Flags = (template.Raw->Flags & ~(0xFFFFu | MethodTableView.HasDispatchMap | MethodTableView.HasPointers)) | MethodTableView.IsDynamic |
                (uint)element.Size | (runs.Count == 0 ? 0 : MethodTableView.HasPointers);
            view.Raw->Related = element.MethodTable;
            view.Raw->HashCode = s_nextHashCode += 0x9E3779B1;
            for (int i = 0; i < vtableSlots; i++)
                view.Vtable[i] = template.Vtable[i];
            for (int i = 0; i < interfaces; i++)
                view.InterfaceMap[i] = template.InterfaceMap[i];
            WriteFields(view, (nint)NativeMemory.AllocZeroed(8), 0);

            if (runs.Count != 0)
            {
                nint* descriptor = (nint*)result;
                *--descriptor = -runs.Count;
                *--descriptor = (2 + leading) * IntPtr.Size;
                foreach ((int skip, int count) in runs)
                {
                    byte* run = (byte*)--descriptor;
                    if (IntPtr.Size == 4)
                    {
                        ((ushort*)run)[0] = (ushort)count;
                        ((ushort*)run)[1] = (ushort)(skip * IntPtr.Size);
                    }
                    else
                    {
                        ((uint*)run)[0] = (uint)count;
                        ((uint*)run)[1] = (uint)(skip * IntPtr.Size);
                    }
                }
            }
            return result;
        }

        private static MethodTableView ParentOf(InterpType type) =>
            new MethodTableView(type.Base == null ? typeof(object).TypeHandle.Value : type.Base.MethodTable);

        private static void WriteFields(MethodTableView view, nint writableData, nint dispatchMap)
        {
            nint objectTable = typeof(object).TypeHandle.Value;
            nint* field = view.Fields;
            *field++ = new MethodTableView(objectTable).TypeManager;
            *field++ = writableData;
            if (dispatchMap != 0)
                *field++ = dispatchMap;
            *field++ = objectTable; // The template. It is only used to make further types from this one.
            *field = 0; // DynamicTypeFlags
        }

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

        private static List<(int, int)> GetSeries(InterpType type, bool isValueType)
        {
            List<(int, int)> series = new();
            if (type.Kind is not (Kind.Ref or Kind.Struct) || type.GCMap is not bool[] map)
                return series;
            int header = isValueType ? IntPtr.Size : 0;
            for (int i = 0; i < map.Length; i++)
            {
                if (!map[i])
                    continue;
                int first = i;
                while (i < map.Length && map[i])
                    i++;
                series.Add((first * IntPtr.Size + header, (i - first) * IntPtr.Size));
            }
            return series;
        }

        private static nint CreateDispatchMap(List<(int Interface, int InterfaceSlot, int Slot)> entries)
        {
            ushort* map = (ushort*)NativeMemory.AllocZeroed((nuint)(4 + 3 * entries.Count) * sizeof(ushort));
            map[0] = (ushort)entries.Count;
            ushort* entry = map + 4;
            foreach ((int interfaceIndex, int interfaceSlot, int slot) in entries)
            {
                *entry++ = checked((ushort)interfaceIndex);
                *entry++ = checked((ushort)interfaceSlot);
                *entry++ = checked((ushort)slot);
            }
            return (nint)map;
        }

        private static void OverrideHostMethods(InterpType type, List<nint> vtable)
        {
            foreach (InterpMethod method in type.Methods)
            {
                if (!method.IsOverride || !method.IsVirtual || method.IsStatic || method.Name == "Finalize")
                    continue;
                InterpType host = type.Base;
                while (host.IsInterpreted)
                    host = host.Base;
                HostMethod declared = null;
                for (; host != null && declared == null; host = host.Base)
                    foreach (MethodInfo candidate in host.Host.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                        if (candidate.IsVirtual && candidate.Name == method.Name && !candidate.IsGenericMethod)
                        {
                            HostMethod match = HostMethod.Get(candidate, candidate.DeclaringType == host.Host ? host : null);
                            if (method.ParametersEqual(match.Parameters))
                                declared = match;
                        }

                // Without a slot, nothing in the app calls this method.
                if (declared == null || !declared.IsCallable || declared.VirtualSlot < 0)
                    continue;
                vtable[declared.VirtualSlot] = StubTable.Allocate(type, method);
            }
        }

        private static void ImplementHostInterfaces(InterpType type, List<nint> vtable, List<(int, int, int)> dispatchMap)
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
                    dispatchMap.Add((i, declared.VirtualSlot, slot));
                }
            }
        }
    }
}
