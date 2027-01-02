// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;

namespace NativeAot.Interpreter
{
    internal readonly struct GenericContext
    {
        private static readonly InterpType[] s_none = Array.Empty<InterpType>();
        private readonly InterpType[] _typeArgs, _methodArgs;

        public GenericContext(InterpType[] typeArgs, InterpType[] methodArgs)
        {
            _typeArgs = typeArgs;
            _methodArgs = methodArgs;
        }

        public InterpType[] TypeArgs => _typeArgs ?? s_none;
        public InterpType[] MethodArgs => _methodArgs ?? s_none;
    }

    /// <summary>A method from a loaded assembly, with its bytecode once it has run.</summary>
    internal sealed unsafe class InterpMethod
    {
        public readonly InterpType Owner;
        public readonly int Row;
        public readonly InterpType[] MethodArgs = Array.Empty<InterpType>();
        public readonly string Name;
        public readonly MethodAttributes Attributes;
        public readonly InterpType ReturnType;
        public readonly InterpType[] Parameters;                // Without "this".
        private readonly Dictionary<string, InterpMethod> _instantiations;

        // Filled by the translator.
        public volatile int* Code;
        public NativeMethod* NativeOrNull;
        public readonly NativeTarget* Member;                   // From "members.c"; instantiations have that of the definition.
        public NativeTarget* Target;                            // What the translator in C knows about it.
        public NativeMethod* Native => NativeOrNull != null ? NativeOrNull : Interpreter.Register(this);
        public int FrameSize, LinkOffset;
        public int ArgsSize, ZeroStart, ZeroSize;
        public int[] ArgOffsets;                                // With "this".
        public NativeClause* Clauses;
        public int ClauseCount;
        public int RegionSlot;
        public bool IsLeaf;                                     // Calls nothing that needs more of the frame memory.
        public bool HasPlainArgs;                               // No structs and no small integers.
        public object[] Data;

        public InterpMethod(InterpType owner, NativeTarget* member) : this(owner, member, null)
        {
            Target = member;
        }

        private InterpMethod(InterpType owner, NativeTarget* member, InterpType[] methodArgs)
        {
            Owner = owner;
            Member = member;
            int row = Row = (int)member->Row;
            Metadata metadata = Assembly.Metadata;
            Name = metadata.String(Table.MethodDef, row, 3);
            Attributes = (MethodAttributes)metadata.Get(Table.MethodDef, row, 2);
            if (methodArgs != null)
                MethodArgs = methodArgs;
            else if (metadata.Find(Table.GenericParam, 2, row << 1 | 1).Count is int count and not 0)
            {
                _instantiations = new();
                MethodArgs = new InterpType[count];
                for (int i = 0; i < count; i++)
                    MethodArgs[i] = SignatureReader.MethodParameter(i);
            }
            if (methodArgs == null)
            {
                members_describe(member);
                NativeMemberCallbacks.Check();
                ReturnType = NativeTranslator.TypeOf(member->Return);
                Parameters = new InterpType[member->Count];
                for (int i = 0; i < Parameters.Length; i++)
                    Parameters[i] = NativeTranslator.TypeOf(member->Parameters[i]);
                return;
            }
            MethodSignature signature = Assembly.ReadMethodSignature(Table.MethodDef, row, Context);
            ReturnType = signature.ReturnType;
            Parameters = signature.ParameterTypes;
        }

        [System.Runtime.InteropServices.DllImport("interploop")] private static extern int members_describe(NativeTarget* method);

        public LoadedAssembly Assembly => (Owner.GenericDefinition ?? Owner).Assembly;
        public GenericContext Context => new GenericContext(Owner.Args, MethodArgs);
        public bool IsStatic => (Attributes & MethodAttributes.Static) != 0;
        public bool IsVirtual => (Attributes & MethodAttributes.Virtual) != 0;
        public bool IsAbstract => (Attributes & MethodAttributes.Abstract) != 0;
        /// <summary>The slot in the vtable for interpreted code, or -1.</summary>
        public int Slot => IsInstantiation ? -1 : Member->Slot;
        public int GenericArity => MethodArgs.Length;
        /// <summary>A generic method with its type arguments, not the definition.</summary>
        public bool IsInstantiation => MethodArgs.Length != 0 && _instantiations == null;

        public InterpMethod Instantiate(InterpType[] args)
        {
            string key = string.Join(",", Array.ConvertAll(args, a => a.Id));
            lock (_instantiations)
            {
                if (!_instantiations.TryGetValue(key, out InterpMethod result))
                    _instantiations.Add(key, result = new InterpMethod(Owner, Member, args));
                return result;
            }
        }

        public void EnsureCode()
        {
            // What the loop reads is ready when this is set, which is later than "Code".
            if (System.Threading.Volatile.Read(ref *(nint*)&Native->Code) != 0)
                return;
            lock (InterpType.Lock)
            {
                if (Native->Code == null)
                {
                    NativeTranslator.Translate(this);
                    NativeMethod* native = Native;
                    HasPlainArgs = !Array.Exists(Parameters, p => p.Kind is Kind.Struct or Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2);
                    native->Data = System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(Data)); // It is pinned.
                    native->FrameSize = FrameSize;
                    native->LinkOffset = LinkOffset;
                    native->ZeroStart = ZeroStart;
                    native->ZeroSize = ZeroSize;
                    native->HasClauses = Clauses == null ? 0 : 1;
                    bool hasStructs = Array.Exists(Parameters, p => p.Kind == Kind.Struct) || ReturnType.Kind == Kind.Struct;
                    if (!HasPlainArgs && !hasStructs)
                        native->SmallArgs = DescribeSmallArgs();
                    if (hasStructs && Clauses == null)
                        native->Shape = DescribeShape();
                    native->StaticArgs = IsStatic ? ArgsSize : -1;
                    native->ArgsSize = ArgsSize;
                    native->ResultSize = ReturnType.Size;
                    native->HostCalls = (HostCall**)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)Data.Length, (nuint)sizeof(void*));
                    for (int i = 0; i < Data.Length; i++)
                        if (Data[i] is HostMethod host)
                            native->HostCalls[i] = host.NativeCall;
                    EntryKind entry = (!hasStructs && Clauses == null ? EntryKind.Plain : 0) | EntryKind.Ready | (IsStatic ? 0 : EntryKind.HasThis);
                    System.Threading.Volatile.Write(ref *(nint*)&native->Code, (nint)Code);
                    System.Threading.Volatile.Write(ref *(int*)&native->Entry, (int)entry);
                }
            }
        }

        // How a stub passes the arguments and takes the result, for "load_args" and "store_result" in "calls.h".
        private int* DescribeShape()
        {
            int* result = (int*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(3 + Parameters.Length), sizeof(int));
            result[0] = ReturnType.IsPassedByReference ? (ReturnType.ContainsReferences ? 3 : 1) : ReturnType.Kind == Kind.Struct ? 4 : 0;
            result[1] = ReturnType.Size;
            result[2] = Parameters.Length;
            for (int i = 0; i < Parameters.Length; i++)
            {
                InterpType type = Parameters[i];
                result[3 + i] = type.Size << 8 | (type.IsPassedByReference ? 0x10 : 0) | (type.Kind is Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2 ? (int)type.Kind : 0);
            }
            return result;
        }

        // Pairs of a kind and an index, then a zero.
        private byte* DescribeSmallArgs()
        {
            byte* result = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(2 * Parameters.Length + 1)), to = result;
            for (int i = 0; i < Parameters.Length; i++)
            {
                if (Parameters[i].Kind is Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2)
                {
                    *to++ = (byte)Parameters[i].Kind;
                    *to++ = (byte)(i + (IsStatic ? 0 : 1));
                }
            }
            *to = 0;
            return result;
        }

        public override string ToString() => $"{Owner}.{Name}";
    }

    /// <summary>A method that was compiled into the app, and how to call it.</summary>
    internal sealed unsafe class HostMethod
    {
        private static readonly Dictionary<(MethodBase, InterpType), HostMethod> s_methods = new();
        private static readonly Dictionary<(HostMethod, string), HostMethod> s_instantiations = new();

        public readonly MethodBase Method;
        public readonly InterpType Owner, ReturnType;
        public readonly InterpType[] Parameters;
        public InterpType[] MethodArgs = Array.Empty<InterpType>();
        public HostMethod GenericDefinition;
        public readonly bool IsStatic, IsVirtual, IsCallable, NeedsBox, IsNullable;
        public readonly nint Thunk, Code, Resolver;
        public readonly int Key = Interpreter.FirstHostKey + System.Threading.Interlocked.Increment(ref s_nextKey);
        public readonly int DirectShape = -1;
        public NativeTarget* Target;
        private static int s_nextKey;

        private HostCall* _nativeCall;

        /// <summary>For "call_host" in "calls.h", or null if only C# can call this.</summary>
        public HostCall* NativeCall
        {
            get
            {
                if (_nativeCall != null || !IsCallable)
                    return _nativeCall;
                if (IsNullable)
                    return _nativeCall = DescribeNullable();
                if (Thunk == 0)
                    return null;
                HostCall* call = (HostCall*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(sizeof(HostCall) + Parameters.Length * sizeof(int)));
                call->Thunk = Thunk;
                call->Code = Code;
                call->Shape = DirectShape;
                call->Flags = (IsStatic ? 1 : 0) | (!IsStatic && Owner.IsValueType ? 2 : 0) | (ReturnType.Kind == Kind.ByRef ? 4 : 0) | (NeedsBox && !IsStatic ? 8 : 0);
                call->BoxType = NeedsBox ? Owner.MethodTable : 0;
                call->BoxSize = NeedsBox ? Owner.Size : 0;
                call->Result = ReturnType.Kind is Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2 ? (int)ReturnType.Kind : 0;
                call->Count = Parameters.Length;
                int* parameters = (int*)(call + 1);
                for (int i = 0; i < Parameters.Length; i++)
                    parameters[i] = Parameters[i].Size << 8 | (Parameters[i].Kind == Kind.ByRef ? 1 : 0);
                return _nativeCall = call;
            }
        }

        private HostCall* DescribeNullable()
        {
            int what = Method.Name switch
            {
                ".ctor" => 1,
                "get_HasValue" => 2,
                "get_Value" => 3,
                "GetValueOrDefault" => Parameters.Length == 0 ? 4 : 5,
                _ => 0,
            };
            if (what == 0)
                return null;
            InterpType value = Owner.Args[0];
            HostCall* call = (HostCall*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(HostCall));
            call->Flags = 16;
            call->Shape = what;
            call->Code = Interpreter.NullableValueOffset(Owner);
            call->Result = value.Kind is Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2 ? (int)value.Kind : 0;
            call->BoxSize = value.Size;
            return call;
        }

        /// <summary>For "CallDirect": the shape, the kind of a small result, and in the sign whether there is a "this". Zero if it cannot be used.</summary>
        public int CallInfo => DirectShape < 0 ? 0 : DirectShape | (IsStatic ? 0 : int.MinValue) |
            (ReturnType.Kind is Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2 ? (int)ReturnType.Kind << 8 : 0);

        private HostMethod(MethodBase method, InterpType owner)
        {
            Method = method;
            Owner = owner;
            MethodBase signature = owner.IsKnownToReflection ? method : DefinitionOf(method, owner.GenericDefinition.Host);
            Parameters = Array.ConvertAll(signature.GetParameters(), p => InterpType.FromHost(p.ParameterType, owner.Args));
            ReturnType = InterpType.FromHost(signature is MethodInfo info ? info.ReturnType : typeof(void), owner.Args);
            IsStatic = method.IsStatic;
            IsVirtual = method.IsVirtual;
            if (method.ContainsGenericParameters)
                return;
            IsNullable = Owner.IsNullable;
            IsCallable = RuntimeAccess.TryGetInvokeInfo(method, out Thunk, out Code, out Resolver) || IsNullable;

            // Code that is shared between instantiations finds its type arguments in the boxed object.
            NeedsBox = Owner.IsValueType && Array.Exists(Owner.Args, a => a.ContainsReferences);
            if (!NeedsBox && !IsNullable && !(Owner.Kind == Kind.Ref && typeof(Delegate).IsAssignableFrom(method.DeclaringType)))
                DirectShape = Interpreter.DirectShapeOf(this);
        }

        // The method with "T" in its signature, for a method of a type with interpreted type arguments.
        private static MethodBase DefinitionOf(MethodBase method, Type definition)
        {
            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (MethodBase candidate in method is ConstructorInfo ? (MethodBase[])definition.GetConstructors(Flags) : definition.GetMethods(Flags))
                if (candidate.HasSameMetadataDefinitionAs(method))
                    return candidate is MethodInfo generic && method is MethodInfo { IsGenericMethod: true, IsGenericMethodDefinition: false }
                        ? generic.MakeGenericMethod(method.GetGenericArguments()) : candidate;
            throw new MissingMethodException(definition.FullName, method.Name);
        }

        /// <summary>
        /// Gets a method of "owner". Reflection finds it on a type with "object" instead of the interpreted type
        /// arguments, which has the same code.
        /// </summary>
        public static HostMethod Get(MethodBase method, InterpType owner = null)
        {
            owner ??= InterpType.FromHost(method.DeclaringType);
            lock (s_methods)
            {
                if (!s_methods.TryGetValue((method, owner), out HostMethod result))
                    s_methods.Add((method, owner), result = new HostMethod(method, owner));
                return result;
            }
        }

        public static HostMethod Instantiate(HostMethod definition, InterpType[] args)
        {
            string key = string.Join(",", Array.ConvertAll(args, a => a.Id));
            lock (s_instantiations)
            {
                if (s_instantiations.TryGetValue((definition, key), out HostMethod result))
                    return result;

                // The runtime can make the instantiation over a class of a loaded assembly if the app has the shared
                // code of the method. If that does not work, "object" is close enough for most methods.
                MethodInfo method = (MethodInfo)definition.Method;
                if (Array.Exists(args, a => !a.IsKnownToReflection) && Array.TrueForAll(args, a => a.Kind == Kind.Ref))
                {
                    try
                    {
                        result = new HostMethod(method.MakeGenericMethod(Array.ConvertAll(args, a => a.RuntimeType)), definition.Owner);
                    }
                    catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or TypeLoadException)
                    {
                    }
                }
                if (result?.IsCallable != true)
                    result = new HostMethod(method.MakeGenericMethod(Array.ConvertAll(args, a => a.Erase().Host)), definition.Owner);
                result.MethodArgs = args;
                result.GenericDefinition = definition;
                s_instantiations.Add((definition, key), result);
                return result;
            }
        }

        public int VirtualSlot => Resolver == 0 ? -1 : RuntimeAccess.GetVirtualSlot(Resolver);

        public override string ToString() => $"{Owner}.{Method.Name}({string.Join(", ", (object[])Parameters)})";
    }
}
