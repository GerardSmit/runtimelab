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
        /// <summary>
        /// Generates the body of CreateArraySortHelper that returns a GenericArraySortHelper, which calls
        /// IComparable&lt;T&gt;.CompareTo directly. Returns null to keep the body of the class library.
        /// </summary>
        public static MethodIL EmitCreateArraySortHelper(MethodDesc target)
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

            ILEmitter emitter = new ILEmitter();
            var codeStream = emitter.NewCodeStream();

            codeStream.Emit(ILOpcode.newobj, emitter.NewToken(helperType.MakeInstantiatedType(instantiation).GetParameterlessConstructor()));
            codeStream.Emit(ILOpcode.ret);

            return emitter.Link(target);
        }

        private static bool IsSharedCode(TypeDesc type)
            => type.IsRuntimeDeterminedSubtype
                || type.IsCanonicalSubtype(CanonicalFormKind.Any)
                || type.ConvertToCanonForm(CanonicalFormKind.Specific) != type;
    }
}
