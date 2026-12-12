// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.Arm
{
    [CLSCompliant(false)]
    public abstract class Crc32 : ArmBase
    {
        internal Crc32() { }

        public static new bool IsSupported { get; } = IsSupportedCore();

        public new abstract class Arm64 : ArmBase.Arm64
        {
            internal Arm64() { }

            public static new bool IsSupported => Crc32.IsSupported;

            public static uint ComputeCrc32(uint crc, ulong data) => Compute(crc, data, sizeof(ulong), false);
            public static uint ComputeCrc32C(uint crc, ulong data) => Compute(crc, data, sizeof(ulong), true);
        }

        public static uint ComputeCrc32(uint crc, byte data) => Compute(crc, data, sizeof(byte), false);
        public static uint ComputeCrc32(uint crc, ushort data) => Compute(crc, data, sizeof(ushort), false);
        public static uint ComputeCrc32(uint crc, uint data) => Compute(crc, data, sizeof(uint), false);
        public static uint ComputeCrc32(uint crc, nuint data) => Arm64.ComputeCrc32(crc, data);
        public static uint ComputeCrc32C(uint crc, byte data) => Compute(crc, data, sizeof(byte), true);
        public static uint ComputeCrc32C(uint crc, ushort data) => Compute(crc, data, sizeof(ushort), true);
        public static uint ComputeCrc32C(uint crc, uint data) => Compute(crc, data, sizeof(uint), true);
        public static uint ComputeCrc32C(uint crc, nuint data) => Arm64.ComputeCrc32C(crc, data);

        private static uint Compute(uint crc, ulong data, int size, bool castagnoli)
            => IsSupported ? ComputeCore(crc, data, size, castagnoli ? 1 : 0) : throw new PlatformNotSupportedException();

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpIsArmCrc32Supported")]
        private static extern bool IsSupportedCore();

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmCrc32")]
        private static extern uint ComputeCore(uint crc, ulong data, int size, int castagnoli);
    }
}
