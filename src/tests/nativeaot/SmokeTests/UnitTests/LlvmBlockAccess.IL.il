// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

.assembly extern mscorlib { }

.assembly LlvmBlockAccess.IL { }

// NAOT-LLVM: struct (block) loads and stores with the "unaligned." and "volatile."
// prefixes, which C# cannot express for a whole struct.
.class public sequential ansi sealed beforefieldinit LlvmBlockAccess.Pair
       extends [mscorlib]System.ValueType
{
  .field public int64 First
  .field public int64 Second
}

.class public abstract sealed LlvmBlockAccess.Blocks
{
  .method public hidebysig static valuetype LlvmBlockAccess.Pair ReadUnaligned(native int address) cil managed noinlining
  {
    .maxstack 1
    ldarg.0
    unaligned. 1
    ldobj LlvmBlockAccess.Pair
    ret
  }

  .method public hidebysig static void WriteUnaligned(native int address, valuetype LlvmBlockAccess.Pair 'value') cil managed noinlining
  {
    .maxstack 2
    ldarg.0
    ldarg.1
    unaligned. 1
    stobj LlvmBlockAccess.Pair
    ret
  }

  .method public hidebysig static valuetype LlvmBlockAccess.Pair ReadVolatile(native int address) cil managed noinlining
  {
    .maxstack 1
    ldarg.0
    volatile.
    ldobj LlvmBlockAccess.Pair
    ret
  }

  .method public hidebysig static void WriteVolatile(native int address, valuetype LlvmBlockAccess.Pair 'value') cil managed noinlining
  {
    .maxstack 2
    ldarg.0
    ldarg.1
    volatile.
    stobj LlvmBlockAccess.Pair
    ret
  }

  .method public hidebysig static void CopyUnalignedVolatile(native int destination, native int source) cil managed noinlining
  {
    .maxstack 3
    ldarg.0
    ldarg.1
    ldc.i4.s 16
    unaligned. 1
    volatile.
    cpblk
    ret
  }
}
