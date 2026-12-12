// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

.assembly extern mscorlib { }

.assembly GcPollLoops.IL { }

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
