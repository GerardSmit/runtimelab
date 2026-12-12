// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

.assembly extern mscorlib { }

.assembly WasmThreads.IL { }

// A 24-byte struct, with and without GC references (a copy of the latter is split into
// field stores with write barriers).
.class public sequential ansi sealed beforefieldinit WasmThreads.Block24
    extends [mscorlib]System.ValueType
{
  .field public int64 A
  .field public int64 B
  .field public int64 C
}

.class public sequential ansi sealed beforefieldinit WasmThreads.RefBlock24
    extends [mscorlib]System.ValueType
{
  .field public object A
  .field public int32 B
  .field public object C
  .field public int64 D
}

// Volatile block operations, which C# cannot emit: "volatile. cpblk" and
// "volatile. initblk" with a constant (24) and a dynamic size, and volatile
// "ldobj"/"stobj" of 24-byte structs.
.class public abstract sealed WasmThreads.VolatileBlocks
{
  .method public hidebysig static void CopyConstant(void* dst, void* src) cil managed noinlining
  {
    .maxstack 3
    ldarg.0
    ldarg.1
    ldc.i4.s 24
    volatile.
    cpblk
    ret
  }

  .method public hidebysig static void InitConstant(void* dst, uint8 'value') cil managed noinlining
  {
    .maxstack 3
    ldarg.0
    ldarg.1
    ldc.i4.s 24
    volatile.
    initblk
    ret
  }

  .method public hidebysig static void CopyDynamic(void* dst, void* src, uint32 size) cil managed noinlining
  {
    .maxstack 3
    ldarg.0
    ldarg.1
    ldarg.2
    volatile.
    cpblk
    ret
  }

  .method public hidebysig static void InitDynamic(void* dst, uint8 'value', uint32 size) cil managed noinlining
  {
    .maxstack 3
    ldarg.0
    ldarg.1
    ldarg.2
    volatile.
    initblk
    ret
  }

  .method public hidebysig static void CopyObject(valuetype WasmThreads.Block24& dst, valuetype WasmThreads.Block24& src) cil managed noinlining
  {
    .maxstack 2
    ldarg.0
    ldarg.1
    volatile.
    ldobj WasmThreads.Block24
    volatile.
    stobj WasmThreads.Block24
    ret
  }

  .method public hidebysig static void CopyRefObject(valuetype WasmThreads.RefBlock24& dst, valuetype WasmThreads.RefBlock24& src) cil managed noinlining
  {
    .maxstack 2
    ldarg.0
    ldarg.1
    volatile.
    ldobj WasmThreads.RefBlock24
    volatile.
    stobj WasmThreads.RefBlock24
    ret
  }
}

// Volatile 8-byte accesses. "Volatile.Read" and "Volatile.Write" of a long use Interlocked on 32-bit targets,
// which needs an aligned address, so these use the "volatile." prefix instead.
.class public abstract sealed WasmThreads.VolatileWide
{
  .method public hidebysig static int64 Load(int64& location) cil managed noinlining
  {
    .maxstack 1
    ldarg.0
    volatile.
    ldind.i8
    ret
  }

  .method public hidebysig static void Store(int64& location, int64 'value') cil managed noinlining
  {
    .maxstack 2
    ldarg.0
    ldarg.1
    volatile.
    stind.i8
    ret
  }
}
