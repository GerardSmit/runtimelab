// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.Arm
{
    [CLSCompliant(false)]
    public abstract class Sha256 : ArmBase
    {
        internal Sha256() { }

        public static new bool IsSupported { get; } = IsSupportedCore();

        public new abstract class Arm64 : ArmBase.Arm64
        {
            internal Arm64() { }
            public static new bool IsSupported => Sha256.IsSupported;
        }

        public static Vector128<uint> HashUpdate1(Vector128<uint> hash_abcd, Vector128<uint> hash_efgh, Vector128<uint> wk)
            => Update(hash_abcd, hash_efgh, wk, Operation.HashUpdate1);

        public static Vector128<uint> HashUpdate2(Vector128<uint> hash_efgh, Vector128<uint> hash_abcd, Vector128<uint> wk)
            => Update(hash_efgh, hash_abcd, wk, Operation.HashUpdate2);

        public static Vector128<uint> ScheduleUpdate0(Vector128<uint> w0_3, Vector128<uint> w4_7)
            => Update(w0_3, w4_7, default, Operation.ScheduleUpdate0);

        public static Vector128<uint> ScheduleUpdate1(Vector128<uint> w0_3, Vector128<uint> w8_11, Vector128<uint> w12_15)
            => Update(w0_3, w8_11, w12_15, Operation.ScheduleUpdate1);

        // Must match the operations in RhpArmSha256.
        private enum Operation
        {
            HashUpdate1,
            HashUpdate2,
            ScheduleUpdate0,
            ScheduleUpdate1
        }

        private static Vector128<uint> Update(Vector128<uint> a, Vector128<uint> b, Vector128<uint> c, Operation operation)
        {
            if (!IsSupported)
                throw new PlatformNotSupportedException();

            UpdateCore(ref a, in b, in c, operation);
            return a;
        }

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpIsArmSha256Supported")]
        private static extern bool IsSupportedCore();

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpArmSha256")]
        private static extern void UpdateCore(ref Vector128<uint> a, in Vector128<uint> b, in Vector128<uint> c, Operation operation);
    }
}
