// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;
using ILCompiler.DependencyAnalysis.Wasm;

namespace ILCompiler.DependencyAnalysis.Llvm
{
    // The signature of a function on any LLVM target, in the value types that WebAssembly has (i32, i64, f32, f64).
    // The LLVM IR writer maps it to "LlvmFunctionType", and the WebAssembly object writer emits it as is.
    public readonly struct LlvmFunctionSignature(WasmValueType result, WasmValueType[] parameters) : IEquatable<LlvmFunctionSignature>
    {
        private readonly WasmValueType _result = result;
        private readonly WasmValueType[] _parameters = parameters;

        [UnscopedRef] public ReadOnlySpan<WasmValueType> Results => (_result is WasmValueType.Invalid) ? [] : new(in _result);
        public ReadOnlySpan<WasmValueType> Parameters => _parameters;

        public override bool Equals(object obj) => obj is LlvmFunctionSignature type && Equals(type);
        public bool Equals(LlvmFunctionSignature other) => Equals(this, other._result, other._parameters);

        public override int GetHashCode()
        {
            HashCode hash = default;
            hash.AddBytes(MemoryMarshal.AsBytes(Results));
            hash.AddBytes(MemoryMarshal.AsBytes(Parameters));
            return hash.ToHashCode();
        }

        public static bool IsFunction(ISymbolNode symbol) =>
            symbol is ExternFunctionSymbolNode or ILlvmFunctionSignatureNode or IMethodNode { Offset: 0 };

        public static bool Equals(LlvmFunctionSignature type, WasmValueType result, ReadOnlySpan<WasmValueType> parameters) =>
            type._result == result && type.Parameters.SequenceEqual(parameters);

        public static bool operator ==(LlvmFunctionSignature left, LlvmFunctionSignature right) => left.Equals(right);
        public static bool operator !=(LlvmFunctionSignature left, LlvmFunctionSignature right) => !(left == right);
    }
}
