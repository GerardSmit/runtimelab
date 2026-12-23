// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Internal.TypeSystem;

using Debug = System.Diagnostics.Debug;

namespace Internal.IL.Stubs
{
    /// <summary>
    /// Intrinsic support around ArraySortHelper&lt;T&gt; and ArraySortHelper&lt;TKey, TValue&gt;.
    /// </summary>
    public static class ArraySortHelperIntrinsics
    {
        public static bool IsDefaultHelperMethod(MethodDesc method)
            => method.Name == "Sort"u8
                && method.OwningType.GetTypeDefinition() is MetadataType helper
                && helper.Name == "DefaultHelper"u8
                && helper.ContainingType is MetadataType owningType
                && (owningType.Name == "ArraySortHelper`1"u8 || owningType.Name == "ArraySortHelper`2"u8)
                && owningType.Namespace == "System.Collections.Generic"u8;

        /// <summary>
        /// Generates the body of ArraySortHelper.DefaultHelper.Sort that calls the same method of
        /// GenericArraySortHelper, which calls IComparable&lt;T&gt;.CompareTo directly. Returns null to keep the body of
        /// the class library.
        /// </summary>
        public static MethodIL EmitDefaultHelperMethod(MethodDesc target)
        {
            // We expect the method to be fully instantiated
            Debug.Assert(!target.IsTypicalMethodDefinition);

            Instantiation instantiation = target.OwningType.Instantiation;

            // Shared code would need the helper to be determined at runtime.
            foreach (TypeDesc type in instantiation)
            {
                if (IsSharedCode(type))
                    return null;
            }

            TypeDesc keyType = instantiation[0];
            if (!keyType.IsValueType || ComparerIntrinsics.ImplementsIComparable(keyType) != true)
                return null;

            MetadataType helperType = target.Context.SystemModule.GetKnownType("System.Collections.Generic"u8,
                instantiation.Length == 1 ? "GenericArraySortHelper`1"u8 : "GenericArraySortHelper`2"u8);

            MethodDesc helperMethod = null;
            foreach (MethodDesc method in helperType.MakeInstantiatedType(instantiation).GetMethods())
            {
                if (!method.Signature.IsStatic && (method.Name == target.Name))
                {
                    Debug.Assert(helperMethod == null && method.Signature.Length == target.Signature.Length);
                    helperMethod = method;
                }
            }

            ILEmitter emitter = new ILEmitter();
            var codeStream = emitter.NewCodeStream();

            // The methods do not use the instance, but the compiler removes the instance methods of a class without any.
            codeStream.Emit(ILOpcode.newobj, emitter.NewToken(helperMethod.OwningType.GetParameterlessConstructor()));
            for (int i = 1; i <= target.Signature.Length; i++)
                codeStream.EmitLdArg(i);
            codeStream.Emit(ILOpcode.call, emitter.NewToken(helperMethod));
            codeStream.Emit(ILOpcode.ret);

            return emitter.Link(target);
        }

        private static bool IsSharedCode(TypeDesc type)
            => type.IsRuntimeDeterminedSubtype
                || type.IsCanonicalSubtype(CanonicalFormKind.Any)
                || type.ConvertToCanonForm(CanonicalFormKind.Specific) != type;
    }
}
