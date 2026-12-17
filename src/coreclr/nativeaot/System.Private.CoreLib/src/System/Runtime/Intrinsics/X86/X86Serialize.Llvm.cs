// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.Llvm
{
    // SERIALIZE is optional even on processors that meet the native runtime baseline.
    // Cache its feature check once per process on first use.
    internal static class X86Serialize
    {
        internal static bool IsSupported { get; } = IsSupportedCore();

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpIsX86SerializeSupported")]
        private static extern bool IsSupportedCore();

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpX86Serialize")]
        internal static extern void Serialize();
    }
}
