// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.Llvm
{
    internal static class Crc32
    {
        internal static bool IsSupported { get; } = IsSupportedCore();

        internal static class Arm64
        {
            internal static uint ComputeCrc32(uint crc, ulong data) => Compute(crc, data, sizeof(ulong), false);
            internal static uint ComputeCrc32C(uint crc, ulong data) => Compute(crc, data, sizeof(ulong), true);
        }

        internal static uint ComputeCrc32(uint crc, byte data) => Compute(crc, data, sizeof(byte), false);
        internal static uint ComputeCrc32(uint crc, ushort data) => Compute(crc, data, sizeof(ushort), false);
        internal static uint ComputeCrc32(uint crc, uint data) => Compute(crc, data, sizeof(uint), false);
        internal static uint ComputeCrc32(uint crc, nuint data) => Compute(crc, data, sizeof(ulong), false);
        internal static uint ComputeCrc32C(uint crc, byte data) => Compute(crc, data, sizeof(byte), true);
        internal static uint ComputeCrc32C(uint crc, ushort data) => Compute(crc, data, sizeof(ushort), true);
        internal static uint ComputeCrc32C(uint crc, uint data) => Compute(crc, data, sizeof(uint), true);
        internal static uint ComputeCrc32C(uint crc, nuint data) => Compute(crc, data, sizeof(ulong), true);

        private static uint Compute(uint crc, ulong data, int size, bool castagnoli)
            => ComputeCore(crc, data, size, castagnoli ? 1 : 0);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpIsArmCrc32Supported")]
        private static extern bool IsSupportedCore();

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmCrc32")]
        private static extern uint ComputeCore(uint crc, ulong data, int size, int castagnoli);
    }
}
