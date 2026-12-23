// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Methods with early exits which call themselves and leave with an explicit tail call, for "splitEarlyExits": moving
// the code behind the early exits into a separate function must not turn a guaranteed tail call into a call that
// takes stack space.

.assembly extern mscorlib { }

.assembly LlvmCodegen.IL { }

.class public auto ansi beforefieldinit LlvmCodegenIL.TailNode
{
  .field public class LlvmCodegenIL.TailNode Left
  .field public class LlvmCodegenIL.TailNode Middle
  .field public class LlvmCodegenIL.TailNode Right
  .field public int32 Value

  .method public hidebysig specialname rtspecialname instance void .ctor() cil managed
  {
    .maxstack 1
    ldarg.0
    call instance void [mscorlib]System.Object::.ctor()
    ret
  }
}

.class public abstract sealed LlvmCodegenIL.TailTrees
{
  // The test only looks at the arguments.
  .method public hidebysig static int64 Sum(class LlvmCodegenIL.TailNode node, int64 total) cil managed
  {
    .maxstack 4
    ldarg.0
    brtrue.s visit
    ldarg.1
    ret
  visit:
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Left
    ldarg.1
    ldarg.0
    ldfld int32 LlvmCodegenIL.TailNode::Value
    conv.i8
    add
    call int64 LlvmCodegenIL.TailTrees::Sum(class LlvmCodegenIL.TailNode, int64)
    starg.s total
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Right
    ldarg.1
    tail.
    call int64 LlvmCodegenIL.TailTrees::Sum(class LlvmCodegenIL.TailNode, int64)
    ret
  }

  // A test reads "Value", which is also used after the test. The traversal stops at a node whose value is zero.
  .method public hidebysig static int64 SumUntilZero(class LlvmCodegenIL.TailNode node, int64 total) cil managed
  {
    .maxstack 4
    .locals init (int32 'value')
    ldarg.0
    brfalse.s done
    ldarg.0
    ldfld int32 LlvmCodegenIL.TailNode::Value
    stloc.0
    ldloc.0
    brtrue.s visit
  done:
    ldarg.1
    ret
  visit:
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Left
    ldarg.1
    ldloc.0
    conv.i8
    add
    call int64 LlvmCodegenIL.TailTrees::SumUntilZero(class LlvmCodegenIL.TailNode, int64)
    starg.s total
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Right
    ldarg.1
    ldloc.0
    conv.i8
    add
    tail.
    call int64 LlvmCodegenIL.TailTrees::SumUntilZero(class LlvmCodegenIL.TailNode, int64)
    ret
  }

  // Two methods which call themselves twice and tail call each other. A tail call to another method cannot become
  // a loop in the JIT, so it stays a tail call of the generated code.
  .method public hidebysig static int64 SumEven(class LlvmCodegenIL.TailNode node, int64 total) cil managed
  {
    .maxstack 4
    ldarg.0
    brtrue.s visit
    ldarg.1
    ret
  visit:
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Left
    ldarg.1
    ldarg.0
    ldfld int32 LlvmCodegenIL.TailNode::Value
    conv.i8
    add
    call int64 LlvmCodegenIL.TailTrees::SumEven(class LlvmCodegenIL.TailNode, int64)
    starg.s total
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Middle
    ldarg.1
    call int64 LlvmCodegenIL.TailTrees::SumEven(class LlvmCodegenIL.TailNode, int64)
    starg.s total
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Right
    ldarg.1
    tail.
    call int64 LlvmCodegenIL.TailTrees::SumOdd(class LlvmCodegenIL.TailNode, int64)
    ret
  }

  .method public hidebysig static int64 SumOdd(class LlvmCodegenIL.TailNode node, int64 total) cil managed
  {
    .maxstack 4
    ldarg.0
    brtrue.s visit
    ldarg.1
    ret
  visit:
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Left
    ldarg.1
    ldarg.0
    ldfld int32 LlvmCodegenIL.TailNode::Value
    conv.i8
    sub
    call int64 LlvmCodegenIL.TailTrees::SumOdd(class LlvmCodegenIL.TailNode, int64)
    starg.s total
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Middle
    ldarg.1
    call int64 LlvmCodegenIL.TailTrees::SumOdd(class LlvmCodegenIL.TailNode, int64)
    starg.s total
    ldarg.0
    ldfld class LlvmCodegenIL.TailNode LlvmCodegenIL.TailNode::Right
    ldarg.1
    tail.
    call int64 LlvmCodegenIL.TailTrees::SumEven(class LlvmCodegenIL.TailNode, int64)
    ret
  }
}
