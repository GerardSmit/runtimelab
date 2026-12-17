// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace System.Runtime.Intrinsics.Llvm
{
    // The LZCNT feature bit is in the extended CPUID range.
    internal static class Lzcnt
    {
        internal static bool IsSupported { get; } = (uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax >= 0x80000001 &&
            (X86Base.CpuId(unchecked((int)0x80000001), 0).Ecx & (1 << 5)) != 0;
    }
}
