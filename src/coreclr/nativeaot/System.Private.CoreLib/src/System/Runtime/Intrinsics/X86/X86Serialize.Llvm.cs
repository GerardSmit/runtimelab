// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.X86
{
    // SERIALIZE is optional even on processors that meet the native runtime baseline.
    // Cache its feature check once per process on first use.
    [CLSCompliant(false)]
    public abstract class X86Serialize : X86Base
    {
        internal X86Serialize() { }

        public static new bool IsSupported { get; } = IsSupportedCore();

        public new abstract class X64 : X86Base.X64
        {
            internal X64() { }

            public static new bool IsSupported => Environment.Is64BitProcess && X86Serialize.IsSupported;
        }

        public static void Serialize()
        {
            if (!IsSupported)
                throw new PlatformNotSupportedException();

            SerializeCore();
        }

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpIsX86SerializeSupported")]
        private static extern bool IsSupportedCore();

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpX86Serialize")]
        private static extern void SerializeCore();
    }
}
