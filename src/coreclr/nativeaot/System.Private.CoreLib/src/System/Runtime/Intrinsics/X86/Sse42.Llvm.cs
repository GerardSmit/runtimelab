// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.Llvm
{
    internal static class Sse42
    {
#if TARGET_64BIT
        internal static class X64
        {
            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSse42Crc32X64")]
            internal static extern ulong Crc32(ulong crc, ulong data);
        }
#endif

        internal static Vector128<long> CompareGreaterThan(Vector128<long> left, Vector128<long> right)
            => Vector128.GreaterThan(left, right);

        internal static uint Crc32(uint crc, byte data) => Crc32Core(crc, data, sizeof(byte));
        internal static uint Crc32(uint crc, ushort data) => Crc32Core(crc, data, sizeof(ushort));
        internal static uint Crc32(uint crc, uint data) => Crc32Core(crc, data, sizeof(uint));

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSse42Crc32")]
        private static extern uint Crc32Core(uint crc, uint data, int size);
    }
}
