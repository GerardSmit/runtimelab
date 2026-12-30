// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

internal static partial class Program
{
    // A count of the width or more is poison in LLVM. It is taken modulo the width, like on x64 and Arm64.
    private static void Shifts()
    {
        int x = Opaque(-1000);
        int n = Opaque(3);
        int shl = LlvmCodegenIL.Shifts.Shl(x, n);
        Check(shl == (x << 3), $"shl: {shl}");
        int shr = LlvmCodegenIL.Shifts.Shr(x, n);
        Check(shr == (x >> 3), $"shr: {shr}");
        int shrUn = LlvmCodegenIL.Shifts.ShrUn(x, n);
        Check(shrUn == (x >>> 3), $"shr.un: {shrUn}");
        long shlLong = LlvmCodegenIL.Shifts.ShlLong(x, n);
        Check(shlLong == ((long)x << 3), $"64-bit shl: {shlLong}");
        int constant = LlvmCodegenIL.Shifts.ShlConstant(x);
        Check(constant == (x << 1), $"shl by a constant: {constant}");
        int native = LlvmCodegenIL.Shifts.ShlNativeCount(x, Opaque((nint)3)); // native count
        Check(native == (x << 3), $"shl by a native int: {native}");
    }
}
