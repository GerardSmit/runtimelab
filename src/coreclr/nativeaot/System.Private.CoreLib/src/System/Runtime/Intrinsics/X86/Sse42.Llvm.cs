// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.X86
{
    [CLSCompliant(false)]
    public abstract class Sse42 : Sse41
    {
        internal Sse42() { }

        // DetectCPUFeatures verifies SSE4.2 at startup on both x86 and x64.
        public static new bool IsSupported => true;

        public new abstract class X64 : Sse41.X64
        {
            internal X64() { }

            public static new bool IsSupported => Environment.Is64BitProcess;

#if TARGET_64BIT
            [MethodImpl(MethodImplOptions.InternalCall)]
            [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSse42Crc32X64")]
            public static extern ulong Crc32(ulong crc, ulong data);
#else
            public static ulong Crc32(ulong crc, ulong data) => throw new PlatformNotSupportedException();
#endif
        }

        public static Vector128<long> CompareGreaterThan(Vector128<long> left, Vector128<long> right)
            => Vector128.GreaterThan(left, right);

        public static uint Crc32(uint crc, byte data) => Crc32Core(crc, data, sizeof(byte));
        public static uint Crc32(uint crc, ushort data) => Crc32Core(crc, data, sizeof(ushort));
        public static uint Crc32(uint crc, uint data) => Crc32Core(crc, data, sizeof(uint));

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpSse42Crc32")]
        private static extern uint Crc32Core(uint crc, uint data, int size);
    }
}
