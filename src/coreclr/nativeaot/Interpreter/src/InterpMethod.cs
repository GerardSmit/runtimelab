// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Metadata;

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

    internal struct Clause
    {
        public ExceptionRegionKind Kind;
        public int TryStart, TryEnd, HandlerStart, HandlerEnd;  // IL offsets.
        public int FilterStart;
        public int Handler, Filter;                             // Code offsets.
        public InterpType CatchType;
        public int Slot;                                        // The exception of a catch, or where a finally returns to.
        public int StackSlot;                                   // Where the handler expects the exception.
    }

    /// <summary>A method from a loaded assembly, with its bytecode once it has run.</summary>
    internal sealed unsafe class InterpMethod
    {
        public readonly InterpType Owner;
        public readonly MethodDefinitionHandle Handle;
        public readonly InterpType[] MethodArgs = Array.Empty<InterpType>();
        public readonly string Name;
        public readonly MethodAttributes Attributes;
        public readonly InterpType ReturnType;
        public readonly InterpType[] Parameters;                // Without "this".
        private readonly Dictionary<string, InterpMethod> _instantiations;

        public int Slot = -1;
        public bool IsOverride;                                 // Overrides a method of a compiled base class.

        // Filled by the translator.
        public volatile int* Code;
        public NativeMethod* NativeOrNull;
        public NativeMethod* Native => NativeOrNull != null ? NativeOrNull : Interpreter.Register(this);
        public int FrameSize, LinkOffset;
        public int ArgsSize, ZeroStart, ZeroSize;
        public int[] ArgOffsets;                                // With "this".
        public Clause[] Clauses;
        public int RegionSlot;
        public bool IsLeaf;                                     // Calls nothing that needs more of the frame memory.
        public bool HasPlainArgs;                               // No structs and no small integers.
        public object[] Data;

        public InterpMethod(InterpType owner, MethodDefinitionHandle handle) : this(owner, handle, null)
        {
        }

        private InterpMethod(InterpType owner, MethodDefinitionHandle handle, InterpType[] methodArgs)
        {
            Owner = owner;
            Handle = handle;
            MethodDefinition definition = Assembly.Reader.GetMethodDefinition(handle);
            Name = Assembly.Reader.GetString(definition.Name);
            Attributes = definition.Attributes;
            if (methodArgs != null)
                MethodArgs = methodArgs;
            else if (definition.GetGenericParameters().Count != 0)
            {
                _instantiations = new();
                MethodArgs = new InterpType[definition.GetGenericParameters().Count];
                for (int i = 0; i < MethodArgs.Length; i++)
                    MethodArgs[i] = SignatureDecoder.MethodParameter(i);
            }
            MethodSignature<InterpType> signature = definition.DecodeSignature(Assembly.Signatures, Context);
            ReturnType = signature.ReturnType;
            Parameters = [.. signature.ParameterTypes];
        }

        public LoadedAssembly Assembly => (Owner.GenericDefinition ?? Owner).Assembly;
        public GenericContext Context => new GenericContext(Owner.Args, MethodArgs);
        public bool IsStatic => (Attributes & MethodAttributes.Static) != 0;
        public bool IsVirtual => (Attributes & MethodAttributes.Virtual) != 0;
        public bool IsNewSlot => (Attributes & MethodAttributes.NewSlot) != 0;
        public bool IsAbstract => (Attributes & MethodAttributes.Abstract) != 0;
        public bool IsPublic => (Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;
        public int GenericArity => MethodArgs.Length;

        public InterpMethod Instantiate(InterpType[] args)
        {
            string key = string.Join(",", Array.ConvertAll(args, a => a.FullName));
            lock (_instantiations)
            {
                if (!_instantiations.TryGetValue(key, out InterpMethod result))
                    _instantiations.Add(key, result = new InterpMethod(Owner, Handle, args));
                return result;
            }
        }

        public bool ParametersEqual(InterpType[] parameters) => Parameters.AsSpan().SequenceEqual(parameters);

        public bool SignatureEquals(InterpMethod other) =>
            ReturnType == other.ReturnType && GenericArity == other.GenericArity && ParametersEqual(other.Parameters);

        public void EnsureCode()
        {
            if (Code != null)
                return;
            lock (InterpType.Lock)
            {
                if (Code == null)
                {
                    new Translator(this).Translate();
                    NativeMethod* native = Native;
                    HasPlainArgs = !Array.Exists(Parameters, p => p.Kind is Kind.Struct or Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2);
                    native->Data = System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(Data)); // It is pinned.
                    native->FrameSize = FrameSize;
                    native->LinkOffset = LinkOffset;
                    native->ZeroStart = ZeroStart;
                    native->ZeroSize = ZeroSize;
                    native->HasClauses = Clauses == null ? 0 : 1;
                    native->Entry = EntryKind.Ready | (IsStatic ? 0 : EntryKind.HasThis) |
                        (IsLeaf && HasPlainArgs && ReturnType.Kind != Kind.Struct && Clauses == null && FrameSize <= (Interpreter.StubWords - 3) * IntPtr.Size ? EntryKind.FitsStub : 0);
                    System.Threading.Volatile.Write(ref *(nint*)&native->Code, (nint)Code);
                }
            }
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
        private static int s_nextKey;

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
            string key = string.Join(",", Array.ConvertAll(args, a => a.FullName));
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
