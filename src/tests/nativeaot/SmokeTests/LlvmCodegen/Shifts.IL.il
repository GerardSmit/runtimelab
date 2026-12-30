// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Shifts whose count C# cannot express: C# masks it, IL does not.

.class public abstract sealed LlvmCodegenIL.Shifts
{
  // The count is at least the width, which "or" shows to the optimizer.
  .method public hidebysig static int32 Shl(int32 x, int32 n) cil managed
  {
    ldarg.0
    ldarg.1
    ldc.i4.s 32
    or
    shl
    ret
  }

  .method public hidebysig static int32 Shr(int32 x, int32 n) cil managed
  {
    ldarg.0
    ldarg.1
    ldc.i4.s 32
    or
    shr
    ret
  }

  .method public hidebysig static int32 ShrUn(int32 x, int32 n) cil managed
  {
    ldarg.0
    ldarg.1
    ldc.i4.s 32
    or
    shr.un
    ret
  }

  .method public hidebysig static int64 ShlLong(int64 x, int32 n) cil managed
  {
    ldarg.0
    ldarg.1
    ldc.i4.s 64
    or
    shl
    ret
  }

  .method public hidebysig static int32 ShlConstant(int32 x) cil managed
  {
    ldarg.0
    ldc.i4.s 33
    shl
    ret
  }

  .method public hidebysig static int32 ShlNativeCount(int32 x, native int n) cil managed
  {
    ldarg.0
    ldarg.1
    shl
    ret
  }
}
