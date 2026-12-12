// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Numerics;
using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.X86
{
    // Keep the CPU tests outside the specialized functions. In particular, LZCNT
    // executes as BSR with different results on processors without that feature.
    [CLSCompliant(false)]
    public abstract class Lzcnt : X86Base
    {
        internal Lzcnt() { }

        public static new bool IsSupported { get; } = (uint)CpuId(unchecked((int)0x80000000), 0).Eax >= 0x80000001 &&
            (CpuId(unchecked((int)0x80000001), 0).Ecx & (1 << 5)) != 0;

        public static uint LeadingZeroCount(uint value)
            => IsSupported ? Count(value) : throw new PlatformNotSupportedException();

        public new abstract class X64 : X86Base.X64
        {
            internal X64() { }

            public static new bool IsSupported => Environment.Is64BitProcess && Lzcnt.IsSupported;

            public static ulong LeadingZeroCount(ulong value)
#if TARGET_64BIT
                => IsSupported ? Count(value) : throw new PlatformNotSupportedException();
#else
                => throw new PlatformNotSupportedException();
#endif
        }

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpLeadingZeroCount32")]
        private static extern uint Count(uint value);

#if TARGET_64BIT
        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpLeadingZeroCount64")]
        private static extern ulong Count(ulong value);
#endif
    }

    [CLSCompliant(false)]
    public abstract class Popcnt : Sse42
    {
        internal Popcnt() { }

        // DetectCPUFeatures verifies POPCNT at startup on both x86 and x64.
        public static new bool IsSupported => true;

        public static uint PopCount(uint value) => (uint)BitOperations.PopCount(value);

        public new abstract class X64 : Sse42.X64
        {
            internal X64() { }

            public static new bool IsSupported => Environment.Is64BitProcess;

            public static ulong PopCount(ulong value)
                => IsSupported ? (ulong)BitOperations.PopCount(value) : throw new PlatformNotSupportedException();
        }
    }
}
