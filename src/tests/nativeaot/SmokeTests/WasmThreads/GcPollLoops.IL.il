// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

.assembly extern mscorlib { }

.assembly GcPollLoops.IL { }

// NAOT-LLVM: a cycle of explicit tail calls has no IL back edge. Both
// transfers must reuse the caller's stack and remain GC safe points.
.class public abstract sealed GcPollLoops.TailCalls
{
  .method public hidebysig static int32 Direct(int32 count) cil managed noinlining
  {
    .maxstack 2
    ldarg.0
    brfalse.s done
    ldarg.0
    ldc.i4.1
    sub
    tail.
    call int32 GcPollLoops.TailCalls::Indirect(int32)
    ret
  done:
    ldc.i4.s 42
    ret
  }

  .method private hidebysig static int32 Indirect(int32 count) cil managed noinlining
  {
    .maxstack 2
    ldarg.0
    ldftn int32 GcPollLoops.TailCalls::Direct(int32)
    tail.
    calli int32(int32)
    ret
  }
}

// Loops whose only back edge returns to the header through a finally: the
// "leave" in the try targets the header, so the cycle is header, try,
// call-finally, finally, call-finally return, header. The body neither
// allocates nor calls anything that polls for a GC.
.class public abstract sealed GcPollLoops.FinallyLoops
{
  .field public static int32 Stop
  .field public static int32 Counter

  .method public hidebysig static int32 MinOpts(int32[] arr) cil managed noinlining nooptimization
  {
    .maxstack 4
    .locals init (int32 sum, int32 i)

  header:
    volatile.
    ldsfld int32 GcPollLoops.FinallyLoops::Stop
    brtrue.s done
    .try
    {
      ldloc.0
      ldarg.0
      ldloc.1
      ldc.i4.7
      and
      ldelem.i4
      add
      stloc.0
      ldloc.1
      ldc.i4.1
      add
      stloc.1
      leave.s header
    }
    finally
    {
      ldsfld int32 GcPollLoops.FinallyLoops::Counter
      ldc.i4.1
      add
      stsfld int32 GcPollLoops.FinallyLoops::Counter
      endfinally
    }

  done:
    ldloc.0
    ret
  }

  .method public hidebysig static int32 Optimized(int32[] arr) cil managed noinlining
  {
    .maxstack 4
    .locals init (int32 sum, int32 i)

  header:
    volatile.
    ldsfld int32 GcPollLoops.FinallyLoops::Stop
    brtrue.s done
    .try
    {
      ldloc.0
      ldarg.0
      ldloc.1
      ldc.i4.7
      and
      ldelem.i4
      add
      stloc.0
      ldloc.1
      ldc.i4.1
      add
      stloc.1
      leave.s header
    }
    finally
    {
      ldsfld int32 GcPollLoops.FinallyLoops::Counter
      ldc.i4.1
      add
      stsfld int32 GcPollLoops.FinallyLoops::Counter
      endfinally
    }

  done:
    ldloc.0
    ret
  }
}

// A loop with two entries is irreducible: it is not a natural loop, and this
// method has no other. The body neither allocates nor calls anything that polls.
.class public abstract sealed GcPollLoops.IrreducibleLoops
{
  .field public static int32 Stop
  .field public static int32 Counter

  .method public hidebysig static void Spin(bool enterInMiddle) cil managed noinlining
  {
    .maxstack 2

    ldarg.0
    brtrue.s middle

  header:
    volatile.
    ldsfld int32 GcPollLoops.IrreducibleLoops::Stop
    brtrue.s done

  middle:
    ldsfld int32 GcPollLoops.IrreducibleLoops::Counter
    ldc.i4.1
    add
    volatile.
    stsfld int32 GcPollLoops.IrreducibleLoops::Counter
    br.s header

  done:
    ret
  }
}
