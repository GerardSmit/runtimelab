// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace System.Runtime.Intrinsics.Llvm
{
    internal static class Aes
    {
        internal static bool IsSupported { get; } = (X86Base.CpuId(1, 0).Ecx & (1 << 25)) != 0;

        internal static Vector128<byte> Encrypt(Vector128<byte> value, Vector128<byte> roundKey)
            => Round(value, roundKey, Operation.Encrypt);

        internal static Vector128<byte> EncryptLast(Vector128<byte> value, Vector128<byte> roundKey)
            => Round(value, roundKey, Operation.EncryptLast);

        internal static Vector128<byte> Decrypt(Vector128<byte> value, Vector128<byte> roundKey)
            => Round(value, roundKey, Operation.Decrypt);

        internal static Vector128<byte> DecryptLast(Vector128<byte> value, Vector128<byte> roundKey)
            => Round(value, roundKey, Operation.DecryptLast);

        internal static Vector128<byte> InverseMixColumns(Vector128<byte> value)
            => Round(value, default, Operation.InverseMixColumns);

        internal static Vector128<byte> KeygenAssist(Vector128<byte> value, [ConstantExpected] byte control)
            => Round(value, default, Operation.KeygenAssist, control);

        // Must match the operations in RhpX86Aes.
        private enum Operation
        {
            Encrypt,
            EncryptLast,
            Decrypt,
            DecryptLast,
            InverseMixColumns,
            KeygenAssist
        }

        private static Vector128<byte> Round(Vector128<byte> value, Vector128<byte> key, Operation operation, int control = 0)
        {
            RoundCore(ref value, in key, operation, control);
            return value;
        }

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpX86Aes")]
        private static extern void RoundCore(ref Vector128<byte> value, in Vector128<byte> key, Operation operation, int control);
    }

    internal static class Pclmulqdq
    {
        internal static bool IsSupported { get; } = (X86Base.CpuId(1, 0).Ecx & (1 << 1)) != 0;

        internal static Vector128<long> CarrylessMultiply(Vector128<long> left, Vector128<long> right, [ConstantExpected] byte control)
            => Multiply(left.AsUInt64(), right.AsUInt64(), control).AsInt64();

        internal static Vector128<ulong> CarrylessMultiply(Vector128<ulong> left, Vector128<ulong> right, [ConstantExpected] byte control)
            => Multiply(left, right, control);

        private static Vector128<ulong> Multiply(Vector128<ulong> left, Vector128<ulong> right, int control)
        {
            MultiplyCore(ref left, in right, control);
            return left;
        }

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeImports.RuntimeLibrary, "RhpX86CarrylessMultiply")]
        private static extern void MultiplyCore(ref Vector128<ulong> left, in Vector128<ulong> right, int control);
    }
}
