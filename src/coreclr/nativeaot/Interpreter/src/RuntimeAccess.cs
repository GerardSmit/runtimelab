// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace NativeAot.Interpreter
{
    /// <summary>
    /// What the interpreter needs from the NativeAOT runtime. Everything it asks is in this file, so that it can
    /// become direct calls once the interpreter is built together with System.Private.CoreLib.
    /// </summary>
    internal static unsafe class RuntimeAccess
    {
        private const string Augments = "Internal.Runtime.Augments.RuntimeAugments, System.Private.CoreLib";
        private const string MethodInfoImpl = "System.Reflection.Runtime.MethodInfos.RuntimeMethodInfo, System.Private.CoreLib";
        private const string ConstructorInfoImpl = "System.Reflection.Runtime.MethodInfos.RuntimeConstructorInfo, System.Private.CoreLib";
        private const string FieldInfoImpl = "System.Reflection.Runtime.FieldInfos.RuntimeFieldInfo, System.Private.CoreLib";
        private const string Callbacks = "Internal.Runtime.Augments.TypeLoaderCallbacks, System.Private.CoreLib";
        private const string BaseInvoker = "Internal.Reflection.Core.Execution.MethodBaseInvoker, System.Private.CoreLib";
        private const string InvokeInfoInvoker = "Internal.Reflection.Execution.MethodInvokers.MethodInvokerWithMethodInvokeInfo, System.Private.Reflection.Execution";
        private const string InvokeInfo = "Internal.Reflection.Execution.MethodInvokeInfo, System.Private.Reflection.Execution";
        private const string DynamicInvokeInfo = "System.Reflection.DynamicInvokeInfo, System.Private.CoreLib";

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "RawNewObject")]
        private static extern object RawNewObject([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle type);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "CreateDelegate")]
        private static extern Delegate CreateDelegate([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle type, IntPtr ldftn, object target, bool isStatic, bool isOpen);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "IsAssignableFrom")]
        private static extern bool IsAssignableFrom([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle dst, RuntimeTypeHandle src);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "BulkMoveWithWriteBarrier")]
        private static extern void BulkMove([UnsafeAccessorType("System.Buffer, System.Private.CoreLib")] object c, ref byte dst, ref byte src, nuint size);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_MethodInvoker")]
        [return: UnsafeAccessorType(BaseInvoker)]
        private static extern object GetMethodInvoker([UnsafeAccessorType(MethodInfoImpl)] object method);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_MethodInvoker")]
        [return: UnsafeAccessorType(BaseInvoker)]
        private static extern object GetConstructorInvoker([UnsafeAccessorType(ConstructorInfoImpl)] object ctor);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetConstructorInvoker")]
        private static extern object GetAnyConstructorInvoker([UnsafeAccessorType("NativeAot.Interpreter.Access, NativeAot.Interpreter.Access")] object c, ConstructorInfo ctor);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_MethodInvokeInfo")]
        [return: UnsafeAccessorType(InvokeInfo)]
        private static extern object GetInvokeInfo([UnsafeAccessorType(InvokeInfoInvoker)] object invoker);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_LdFtnResult")]
        private static extern IntPtr GetLdFtnResult([UnsafeAccessorType(InvokeInfo)] object info);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_VirtualResolveData")]
        private static extern IntPtr GetVirtualResolveData([UnsafeAccessorType(InvokeInfo)] object info);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_InvokeThunk")]
        private static extern IntPtr GetInvokeThunk([UnsafeAccessorType(DynamicInvokeInfo)] object info);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Offset")]
        private static extern int GetOffset([UnsafeAccessorType(FieldInfoImpl)] object field);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "NewArray")]
        private static extern Array NewArray([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle type, int length);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "IsGenericType")]
        private static extern bool IsGenericType([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle type);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "IsArrayType")]
        private static extern bool IsArrayType([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle type);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetArrayRankOrMinusOneForSzArray")]
        private static extern int GetArrayRank([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle type);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetRelatedParameterTypeHandle")]
        private static extern RuntimeTypeHandle GetElementType([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle type);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetGenericInstantiation")]
        private static extern RuntimeTypeHandle GetInstantiation([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle type, out RuntimeTypeHandle[] args);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_TypeLoaderCallbacks")]
        [return: UnsafeAccessorType(Callbacks)]
        private static extern object GetTypeLoader([UnsafeAccessorType(Augments)] object c);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryGetConstructedGenericTypeForComponents")]
        private static extern bool TryInstantiate([UnsafeAccessorType(Callbacks)] object loader, RuntimeTypeHandle definition, RuntimeTypeHandle[] args, out RuntimeTypeHandle result);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryGetArrayTypeForElementType")]
        private static extern bool TryMakeArray([UnsafeAccessorType(Callbacks)] object loader, RuntimeTypeHandle element, bool isMdArray, int rank, out RuntimeTypeHandle result);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SetTypeInfo")]
        private static extern void SetTypeInfo([UnsafeAccessorType("NativeAot.Interpreter.Access, NativeAot.Interpreter.Access")] object c, RuntimeTypeHandle type,
            string name, string @namespace, string fullName, string assembly, int attributes, Type declaringType, bool isByRefLike, string[] enumNames, object[] enumValues, bool isFlags);

        /// <summary>Gives reflection the names of an interpreted type, which has no metadata in the app.</summary>
        public static void SetTypeInfo(nint methodTable, string name, string @namespace, string fullName, string assembly, TypeAttributes attributes,
            Type declaringType, bool isByRefLike, string[] enumNames, object[] enumValues, bool isFlags) =>
            SetTypeInfo(null, RuntimeTypeHandle.FromIntPtr(methodTable), name, @namespace, fullName, assembly, (int)attributes, declaringType, isByRefLike, enumNames, enumValues, isFlags);

        public static Array NewArray(nint methodTable, int length)
        {
            if (length < 0)
                throw new OverflowException();
            return NewArray(null, RuntimeTypeHandle.FromIntPtr(methodTable), length);
        }

        /// <summary>Creates a generic type with the type loader of the runtime. Unlike reflection, that does not need names.</summary>
        public static nint Instantiate(nint definition, nint[] args) =>
            TryInstantiate(GetTypeLoader(null), RuntimeTypeHandle.FromIntPtr(definition), Array.ConvertAll(args, RuntimeTypeHandle.FromIntPtr), out RuntimeTypeHandle result)
                ? result.Value : 0;

        public static nint MakeArray(nint element, int rank) =>
            TryMakeArray(GetTypeLoader(null), RuntimeTypeHandle.FromIntPtr(element), rank < 0, rank < 0 ? -rank : 1, out RuntimeTypeHandle result)
                ? result.Value : 0;

        /// <summary>Takes an array type (then the rank is not 0) or a generic type (then there are arguments) apart.</summary>
        public static nint Decompose(nint methodTable, out int rank, out nint[] args)
        {
            RuntimeTypeHandle type = RuntimeTypeHandle.FromIntPtr(methodTable);
            rank = 0;
            args = null;
            if (IsArrayType(null, type))
            {
                int dimensions = GetArrayRank(null, type);
                rank = dimensions == -1 ? 1 : -dimensions;
                return GetElementType(null, type).Value;
            }
            if (!IsGenericType(null, type))
                return 0;
            nint definition = GetInstantiation(null, type, out RuntimeTypeHandle[] handles).Value;
            args = Array.ConvertAll(handles, h => h.Value);
            return definition;
        }

        public static object NewObject(nint methodTable) => RawNewObject(null, RuntimeTypeHandle.FromIntPtr(methodTable));

        public static Delegate NewDelegate(nint methodTable, nint code, object target, bool isStatic, bool isOpen) =>
            CreateDelegate(null, RuntimeTypeHandle.FromIntPtr(methodTable), code, target, isStatic, isOpen);

        public static bool IsAssignable(nint to, nint from) =>
            to == from || IsAssignableFrom(null, RuntimeTypeHandle.FromIntPtr(to), RuntimeTypeHandle.FromIntPtr(from));

        public static void CopyWithBarrier(byte* dst, byte* src, int size) => BulkMove(null, ref *dst, ref *src, (nuint)size);

        public static int FieldOffset(FieldInfo field) => GetOffset(field);

        /// <summary>
        /// Gets how to call a compiled method: a thunk that takes pointers to the arguments, the code of the method,
        /// and the cell that finds the override of a virtual method (or zero).
        /// </summary>
        public static bool TryGetInvokeInfo(MethodBase method, out nint thunk, out nint code, out nint resolver)
        {
            thunk = code = resolver = 0;
            object invoker;
            try
            {
                // Reflection does not invoke the constructor of an abstract class, but classes that derive from it call it.
                invoker = method is ConstructorInfo { DeclaringType.IsAbstract: true, IsStatic: false } constructor ? GetAnyConstructorInvoker(null, constructor)
                    : method is ConstructorInfo ? GetConstructorInvoker(method) : GetMethodInvoker(method);
            }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
            {
                return false; // The method was trimmed.
            }

            if (invoker == null)
                return false;

            // Some methods (string constructors, Nullable<T>) have invokers without compiled code behind them.
            for (Type t = invoker.GetType(); ; t = t.BaseType)
            {
                if (t == null)
                    return false;
                if (t.Name == "MethodInvokerWithMethodInvokeInfo")
                    break;
            }

            object info = GetInvokeInfo(invoker);
            thunk = GetInvokeThunk(info);
            code = GetLdFtnResult(info);
            resolver = GetVirtualResolveData(info);
            return true;
        }

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ResolveDispatchOnType")]
        private static extern IntPtr ResolveDispatchOnType([UnsafeAccessorType(Augments)] object c, RuntimeTypeHandle instanceType, RuntimeTypeHandle declaringType, int slot);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ResolveMethod")]
        private static extern IntPtr ResolveGenericVirtual([UnsafeAccessorType("Internal.Runtime.CompilerServices.OpenMethodResolver, System.Private.CoreLib")] object c, IntPtr resolver, object self);

        /// <summary>Finds the code that a virtual or interface call of a compiled method runs for a type.</summary>
        public static nint ResolveVirtual(HostMethod method, object self)
        {
            ResolverLayout* layout = (ResolverLayout*)method.Resolver;
            if (layout->ResolveType != 0)
                return ResolveGenericVirtual(null, method.Resolver, self);
            return ResolveVirtualOfType(method, MethodTableOf(self));
        }

        /// <summary>The same for a method that is not generic, which needs no object.</summary>
        public static nint ResolveVirtualOfType(HostMethod method, nint methodTable) =>
            ResolveDispatchOnType(null, RuntimeTypeHandle.FromIntPtr(methodTable), RuntimeTypeHandle.FromIntPtr(method.Owner.MethodTable), (int)((ResolverLayout*)method.Resolver)->Slot);

        // Keep in sync with the fields of "OpenMethodResolver".
        private struct ResolverLayout
        {
            public short ResolveType;
            public nint Reader;
            public int Handle;
            public nint Slot;
            public nint NonVirtualCode;
            public nint DeclaringType;
        }

        /// <summary>Gets the slot of a virtual method, in the vtable of its class or in its interface.</summary>
        public static int GetVirtualSlot(nint resolver)
        {
            ResolverLayout* layout = (ResolverLayout*)resolver;
            return layout->ResolveType == 0 ? (int)layout->Slot : -1;
        }

        private sealed class RawObject { public byte Data; }

        public static nint MethodTableOf(object o) => Unsafe.Subtract(ref Unsafe.As<byte, nint>(ref Unsafe.As<RawObject>(o).Data), 1);
    }
}
