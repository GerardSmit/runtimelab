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
        public int FrameSize;
        public int ArgsSize, ZeroStart, ZeroSize;
        public int[] ArgOffsets;                                // With "this".
        public Clause[] Clauses;
        public int RegionSlot;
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
                    new Translator(this).Translate();
            }
        }

        public override string ToString() => $"{Owner}.{Name}";
    }

    /// <summary>A method that was compiled into the app, and how to call it.</summary>
    internal sealed unsafe class HostMethod
    {
        private static readonly Dictionary<(MethodBase, InterpType), HostMethod> s_methods = new();

        public readonly MethodBase Method;
        public readonly InterpType Owner, ReturnType;
        public readonly InterpType[] Parameters;
        public readonly bool IsStatic, IsVirtual, IsCallable, NeedsBox, IsNullable;
        public readonly nint Thunk, Code, Resolver;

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

        public int VirtualSlot => Resolver == 0 ? -1 : RuntimeAccess.GetVirtualSlot(Resolver);

        public override string ToString() => $"{Owner}.{Method.Name}({string.Join(", ", (object[])Parameters)})";
    }
}
