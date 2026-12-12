// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;

using Internal.TypeSystem;

namespace ILCompiler.DependencyAnalysis.Wasm
{
    public enum LlvmValueType : byte
    {
        Void,
        I8,
        I16,
        I32,
        I64,
        Float,
        Double,
        Ptr,
    }

    public readonly struct LlvmFunctionType(LlvmValueType result, LlvmValueType[] parameters)
    {
        public LlvmValueType Result { get; } = result;
        public ReadOnlySpan<LlvmValueType> Parameters => parameters;

        public static LlvmFunctionType FromWasm(WasmFunctionType type)
        {
            static LlvmValueType Convert(WasmValueType type) => type switch
            {
                WasmValueType.Invalid => LlvmValueType.Void,
                WasmValueType.I32 => LlvmValueType.I32,
                WasmValueType.I64 => LlvmValueType.I64,
                WasmValueType.F32 => LlvmValueType.Float,
                WasmValueType.F64 => LlvmValueType.Double,
                _ => throw new UnreachableException(type.ToString())
            };

            ReadOnlySpan<WasmValueType> wasmParameters = type.Parameters;
            LlvmValueType[] parameters = new LlvmValueType[wasmParameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                parameters[i] = Convert(wasmParameters[i]);
            }

            return new LlvmFunctionType(type.Results.Length == 0 ? LlvmValueType.Void : Convert(type.Results[0]), parameters);
        }

        public WasmFunctionType ToWasm(TargetDetails target)
        {
            WasmValueType Convert(LlvmValueType type) => type switch
            {
                LlvmValueType.Void => WasmValueType.Invalid,
                LlvmValueType.I8 or LlvmValueType.I16 or LlvmValueType.I32 => WasmValueType.I32,
                LlvmValueType.I64 => WasmValueType.I64,
                LlvmValueType.Float => WasmValueType.F32,
                LlvmValueType.Double => WasmValueType.F64,
                LlvmValueType.Ptr => WasmAbi.GetNaturalIntType(target),
                _ => throw new UnreachableException(type.ToString())
            };

            ReadOnlySpan<LlvmValueType> llvmParameters = Parameters;
            WasmValueType[] wasmParameters = new WasmValueType[llvmParameters.Length];
            for (int i = 0; i < wasmParameters.Length; i++)
            {
                wasmParameters[i] = Convert(llvmParameters[i]);
            }

            return new WasmFunctionType(Convert(Result), wasmParameters);
        }
    }

    // Nodes that represent functions with a compiler-defined (as opposed to a method-derived) LLVM signature.
    public interface ILlvmFunctionNode
    {
        public LlvmFunctionType GetLlvmFunctionType(NodeFactory factory);
    }

    //
    // The LLVM-level signatures of functions. These mirror exactly the function types that the LLVM Jit
    // (src/coreclr/jit/llvmcodegen.cpp, "createFunctionType" and friends) uses for the same methods; pointer
    // types in particular are NOT interchangeable with integers in LLVM IR.
    //
    // Unlike "WasmAbi", which maps every pointer-like value to an integer:
    //  - Shadow stack, object references, byrefs, unmanaged pointers, function pointers, return buffers,
    //    "by reference" structs and the generic context are 'ptr' (llvmtypes.cpp: "getLlvmTypeForVarType",
    //    "getLlvmTypeForCorInfoType"; llvmlower.cpp: "initializeLlvmArgInfo").
    //  - 'nint' / 'nuint' are integers of the pointer size.
    //  - Small integers are not widened: bool, (s)byte are i8; char, (u)short are i16.
    //  - Enums use their underlying type; "trivial" structs (see "WasmAbi.GetPrimitiveTypeForTrivialWasmStruct")
    //    use the type of their single scalar field (llvm.cpp: "getLlvmArgTypeForArg", "getLlvmReturnType").
    //
    public static class LlvmAbi
    {
        public static string GetTypeName(LlvmValueType type) => type switch
        {
            LlvmValueType.Void => "void",
            LlvmValueType.I8 => "i8",
            LlvmValueType.I16 => "i16",
            LlvmValueType.I32 => "i32",
            LlvmValueType.I64 => "i64",
            LlvmValueType.Float => "float",
            LlvmValueType.Double => "double",
            LlvmValueType.Ptr => "ptr",
            _ => throw new UnreachableException(type.ToString())
        };

        public static LlvmValueType GetNaturalIntType(TargetDetails target) =>
            target.PointerSize == 4 ? LlvmValueType.I32 : LlvmValueType.I64;

        public static LlvmFunctionType GetFunctionType(MethodDesc method, WasmFunctionAbiOptions options = 0)
        {
            MethodSignature signature = method.Signature;
            LlvmValueType returnType = GetReturnType(signature.ReturnType, out bool isReturnByRef);

            LlvmValueType[] parameters = new LlvmValueType[signature.Length + 4];
            int index = 0;
            if ((options & WasmFunctionAbiOptions.IsNative) == 0)
            {
                parameters[index++] = LlvmValueType.Ptr; // Shadow stack.
            }

            // An explicit 'this' is the first parameter of the signature, but it is passed as 'this'.
            if (!signature.IsStatic)
            {
                parameters[index++] = LlvmValueType.Ptr;
            }

            if (isReturnByRef)
            {
                parameters[index++] = LlvmValueType.Ptr;
            }

            if (method.RequiresInstArg())
            {
                parameters[index++] = LlvmValueType.Ptr;
            }

            for (int i = signature.IsExplicitThis ? 1 : 0; i < signature.Length; i++)
            {
                parameters[index++] = GetArgType(signature[i]);
            }

            Array.Resize(ref parameters, index);
            return new LlvmFunctionType(returnType, parameters);
        }

        // Gets the type of the function that the Jit generates for "method" (or that it calls, for imported ones).
        public static LlvmFunctionType GetFunctionType(MethodDesc method, out bool isNative)
        {
            // Reverse P/Invokes use the native calling convention (no shadow stack).
            // TODO-LLVM: like in the Jit ("getLlvmArgTypeForArg"), the native calling convention is the WASM C ABI for all
            // targets (structs by reference unless trivially a scalar, no "zeroext"/"signext" for small integers, no
            // calling conventions). Per-target ABI lowering is needed for the non-WASM targets.
            isNative = method.IsUnmanagedCallersOnly;
            return GetFunctionType(method, isNative ? WasmFunctionAbiOptions.IsNative : 0);
        }

        public static bool TryGetFunctionType(NodeFactory factory, ISymbolNode symbol, out LlvmFunctionType type)
        {
            switch (symbol)
            {
                case ILlvmFunctionNode llvmFunctionNode:
                    type = llvmFunctionNode.GetLlvmFunctionType(factory);
                    return true;
                case IMethodNode { Offset: 0 } methodNode:
                    type = GetFunctionType(methodNode.Method, out _);
                    return true;
                case ExternFunctionSymbolNode externFunctionNode and not IWasmFunctionNode:
                    return factory.ExternFunctionSignatures.TryGetLlvmFunctionType(factory, externFunctionNode.Utf8Name, out type);
                default:
                    type = default;
                    return false;
            }
        }

        private static LlvmValueType GetReturnType(TypeDesc sigReturnType, out bool isPassedByRef)
        {
            TypeDesc returnType = sigReturnType;
            if (IsStruct(sigReturnType))
            {
                returnType = WasmAbi.GetPrimitiveTypeForTrivialWasmStruct(sigReturnType);
            }

            isPassedByRef = returnType == null;
            return isPassedByRef ? LlvmValueType.Void : GetTypeForTypeDesc(returnType);
        }

        private static LlvmValueType GetArgType(TypeDesc sigArgType)
        {
            TypeDesc argType = sigArgType;
            if (IsStruct(sigArgType))
            {
                argType = WasmAbi.GetPrimitiveTypeForTrivialWasmStruct(sigArgType);
                if (argType == null)
                {
                    return LlvmValueType.Ptr; // Passed by reference.
                }
            }

            return GetTypeForTypeDesc(argType);
        }

        private static LlvmValueType GetTypeForTypeDesc(TypeDesc type)
        {
            switch (type.Category)
            {
                case TypeFlags.Boolean:
                case TypeFlags.SByte:
                case TypeFlags.Byte:
                    return LlvmValueType.I8;

                case TypeFlags.Int16:
                case TypeFlags.UInt16:
                case TypeFlags.Char:
                    return LlvmValueType.I16;

                case TypeFlags.Int32:
                case TypeFlags.UInt32:
                    return LlvmValueType.I32;

                case TypeFlags.Int64:
                case TypeFlags.UInt64:
                    return LlvmValueType.I64;

                case TypeFlags.IntPtr:
                case TypeFlags.UIntPtr:
                    return GetNaturalIntType(type.Context.Target);

                case TypeFlags.Array:
                case TypeFlags.SzArray:
                case TypeFlags.ByRef:
                case TypeFlags.Class:
                case TypeFlags.Interface:
                case TypeFlags.Pointer:
                case TypeFlags.FunctionPointer:
                    return LlvmValueType.Ptr;

                case TypeFlags.Single:
                    return LlvmValueType.Float;

                case TypeFlags.Double:
                    return LlvmValueType.Double;

                case TypeFlags.Enum:
                    return GetTypeForTypeDesc(type.UnderlyingType);

                case TypeFlags.Void:
                    return LlvmValueType.Void;

                default:
                    throw new UnreachableException(type.Category.ToString());
            }
        }

        private static bool IsStruct(TypeDesc type) => type.Category is TypeFlags.ValueType or TypeFlags.Nullable;
    }
}
