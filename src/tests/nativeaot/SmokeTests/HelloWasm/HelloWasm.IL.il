// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

.assembly extern mscorlib { }

.assembly HelloWasm.IL { }

.class public CpObj.CpObjTest
{
  .method public hidebysig static void CpObj(valuetype CpObj.TestValue& dest, valuetype CpObj.TestValue& src)
  {
    ldarg.0
    ldarg.1
    cpobj CpObj.TestValue
    ret
  }
}

.class public value sealed CpObj.TestValue
{
  .field public int32 Field;
}

.class public abstract sealed CkFinite.CkFiniteTest
{
  .method public static bool CkFinite32(float32)
  {
    .maxstack 5
    try_start:
      ldarg 0
      ckfinite
      pop   //remove the value from the stack
      leave try_end
    try_end:
      ldc.i4 0x00000001
      ret
    handler_start:
      pop //remove the exception ref from the stack
      leave done
    handler_end:
    done:
      ldc.i4 0x00000000
      ret
    .try try_start to try_end catch [mscorlib]System.OverflowException handler handler_start to handler_end
  }

  .method public static bool CkFinite64(float64)
  {
    .maxstack 5
    try_start:
      ldarg 0
      ckfinite
      pop //remove the value from the stack
      leave try_end
    try_end:
      ldc.i4 0x00000001
      ret
    handler_start:
      pop //remove the exception ref from the stack
      leave done
    handler_end:
    done:
      ldc.i4 0x00000000
      ret
    .try try_start to try_end catch [mscorlib]System.OverflowException handler handler_start to handler_end
  }
}

.typedef [mscorlib]System.ICloneable as ICloneable

.class public ILHelpers.ILHelpersTest
{
  // RVA static field
  .field public static int32 StaticInitedInt at D_00004000
  .data D_00004000 = bytearray (12 34 56 78)

  .method public static void EatArgs(string, object)
  {
    ret
  }

  .method public static void EatArg(object)
  {
    ret
  }

  // This is copied from the test case for https://github.com/dotnet/runtime/issues/9210.
  .method public static int32 InlineAssignByte()
  {
    .locals init (
      int8 local,
      object b
    )
    ldstr "InlineAssignByte"
    ldc.i4 300
    dup
    stloc.0
    box int32
    stloc.1
    ldloc.1
    call void ILHelpers.ILHelpersTest::EatArgs(string, object)
    ldstr "InlineAssignByte"
    ldloc.0
    box int32
    call void ILHelpers.ILHelpersTest::EatArgs(string, object)
    ldloc.1
    //after the unboxing and truncation on the way in ensure that we can subtract 200 and end up with the expected 100 return value
    unbox.any int32
    ldc.i4 200
    sub
    ret
  }
  .method public static int32 DupTest(int32&)
  {
    .locals init (
      int32 local,
      int32 local2
    )
    ldarg.0
    //push a bunch of entries onto the stack using dup, we will consume them through the rest of this method
    dup
    dup
    dup
    dup
    dup
    //first off lets ensure the passed parameter was pointing to an int of less than 10 (it should be 9)
    ldind.i4
    ldc.i4 10
    clt
    brtrue target
    //this is just trying to mess with the stack accross basic block boundries
    //it should actually leave the evaluation stack unchanged in the end
    pop
    dup
    //make sure we can deref one of our duplicate int refs and box it without any trouble
    target: ldind.i4
    box int32
    call void ILHelpers.ILHelpersTest::EatArg(object)
    //deref one of our duplicates and add 1 to it, this should not write back to the parameter it should only be stored in the local
    ldind.i4 
    ldc.i4 1
    add
    stloc.0
    //load one of our duplicates and add 200 to it, we're eventually going to return this value and test for it in the caller
    ldind.i4
    ldc.i4 200
    add
    //this should write back into the parameter
    stind.i4
    ldloc.0
    dup
    add
    dup
    stloc.1
    ldloc.0
    ceq
    //if the added value equals the source value we've got something writing to its original StackEntry instead of a dup
    brtrue failure
    ldind.i4
    ret
    failure:
    pop
    ldc.i4 0
    ret
  }

  .method public static bool BneSbyteExtend()
  {
    // Method begins at RVA 0x2050
    // Code size 8 (0x8)
    .maxstack 8

    .locals init (
        [0] int8
    )

    ldc.i4.m1
    stloc.0
    ldloc.0
    ldc.i4.m1
    bne.un.s failure

    ldc.i4.1
    ret

    failure:
    ldc.i4.0
    ret
  }

  .method public static int32 TestLdTokenMethod(int32)
  {
    ldarg.0
    ret
  }

  .method public static object LdMethodToken()
  {
    ldtoken method int32 ILHelpers.ILHelpersTest::TestLdTokenMethod(int32)
    call class [mscorlib]System.Reflection.MethodBase [mscorlib]System.Reflection.MethodBase::GetMethodFromHandle(valuetype [mscorlib]System.RuntimeMethodHandle)
    ret
  }

  .method public static bool TestLdvirtftnVTable(object obj)
  {
    ldarg obj
    ldarg obj
    call void* .this::GetToStringFunctionPointer(object)
    calli instance string()
    ldarg obj
    callvirt instance string object::ToString()
    call bool string::Equals(string, string)
    ret
  }

  .method private static void* GetToStringFunctionPointer(object obj) noinlining
  {
    ldarg obj
    ldvirtftn instance string object::ToString()
    ret
  }

  .method public static bool TestLdvirtftnInterface(class ICloneable obj)
  {
    ldarg obj
    ldarg obj
    call void* .this::GetCloneFunctionPointer(class ICloneable)
    calli instance object()
    ldarg obj
    callvirt instance object ICloneable::Clone()
    ceq
    ret
  }

  .method private static void* GetCloneFunctionPointer(class ICloneable obj) noinlining
  {
    ldarg obj
    ldvirtftn instance object ICloneable::Clone()
    ret
  }
}

// Calls through function pointers with an explicit 'this' in the signature: the first parameter of the signature is
// the 'this' of the callee and must be passed where an instance method expects it, before the return buffer.
.class public value sealed ExplicitThis.Large
{
  .field public int32 A
  .field public int32 B
  .field public int32 C
  .field public int32 D
}

.class public ExplicitThis.Target
{
  .field public int32 Value

  .method public specialname rtspecialname instance void .ctor(int32 'value')
  {
    ldarg.0
    call instance void [mscorlib]System.Object::.ctor()
    ldarg.0
    ldarg.1
    stfld int32 ExplicitThis.Target::Value
    ret
  }

  .method public instance int32 Add(int32 x) noinlining
  {
    ldarg.0
    ldfld int32 ExplicitThis.Target::Value
    ldarg.1
    add
    ret
  }

  .method public explicit instance int32 AddExplicit(class ExplicitThis.Target self, int32 x) noinlining
  {
    ldarg.0
    ldfld int32 ExplicitThis.Target::Value
    ldarg.1
    add
    ret
  }

  .method public explicit instance int32 SubtractExplicit(class ExplicitThis.Target self, int32 x) aggressiveinlining
  {
    ldarg.0
    ldfld int32 ExplicitThis.Target::Value
    ldarg.1
    sub
    ret
  }

  .method public explicit instance valuetype ExplicitThis.Large GetLargeExplicit(class ExplicitThis.Target self, int32 x) noinlining
  {
    .locals init (valuetype ExplicitThis.Large result)
    ldloca result
    ldarg.0
    ldfld int32 ExplicitThis.Target::Value
    stfld int32 ExplicitThis.Large::A
    ldloca result
    ldarg.1
    stfld int32 ExplicitThis.Large::B
    ldloc result
    ret
  }

  .method public instance valuetype ExplicitThis.Large GetLarge(int32 x) noinlining
  {
    .locals init (valuetype ExplicitThis.Large result)
    ldloca result
    ldarg.0
    ldfld int32 ExplicitThis.Target::Value
    stfld int32 ExplicitThis.Large::A
    ldloca result
    ldarg.1
    stfld int32 ExplicitThis.Large::B
    ldloca result
    ldc.i4 3
    stfld int32 ExplicitThis.Large::C
    ldloca result
    ldc.i4 4
    stfld int32 ExplicitThis.Large::D
    ldloc result
    ret
  }

  .method public instance int32 Sum(valuetype ExplicitThis.Large large) noinlining
  {
    ldarg.0
    ldfld int32 ExplicitThis.Target::Value
    ldarga large
    ldfld int32 ExplicitThis.Large::A
    add
    ldarga large
    ldfld int32 ExplicitThis.Large::D
    add
    ret
  }
}

.class public value sealed ExplicitThis.ValueTarget
{
  .field public int32 Value

  .method public instance int32 Add(int32 x) noinlining
  {
    ldarg.0
    ldfld int32 ExplicitThis.ValueTarget::Value
    ldarg.1
    add
    ret
  }
}

.class public abstract sealed ExplicitThis.ExplicitThisTest
{
  .method public static bool TestClass()
  {
    ldc.i4 37
    newobj instance void ExplicitThis.Target::.ctor(int32)
    ldc.i4 5
    ldftn instance int32 ExplicitThis.Target::Add(int32)
    calli explicit instance int32(class ExplicitThis.Target, int32)
    ldc.i4 42
    ceq
    ret
  }

  .method public static bool TestReturnBuffer()
  {
    .locals init (valuetype ExplicitThis.Large result)
    ldc.i4 37
    newobj instance void ExplicitThis.Target::.ctor(int32)
    ldc.i4 2
    ldftn instance valuetype ExplicitThis.Large ExplicitThis.Target::GetLarge(int32)
    calli explicit instance valuetype ExplicitThis.Large(class ExplicitThis.Target, int32)
    stloc result
    ldloc result
    ldfld int32 ExplicitThis.Large::A
    ldc.i4 37
    bne.un fail
    ldloc result
    ldfld int32 ExplicitThis.Large::B
    ldc.i4 2
    bne.un fail
    ldloc result
    ldfld int32 ExplicitThis.Large::D
    ldc.i4 4
    bne.un fail
    ldc.i4.1
    ret
  fail:
    ldc.i4.0
    ret
  }

  .method public static bool TestStructArgument()
  {
    .locals init (valuetype ExplicitThis.Large large)
    ldloca large
    ldc.i4 10
    stfld int32 ExplicitThis.Large::A
    ldloca large
    ldc.i4 100
    stfld int32 ExplicitThis.Large::D
    ldc.i4 1
    newobj instance void ExplicitThis.Target::.ctor(int32)
    ldloc large
    ldftn instance int32 ExplicitThis.Target::Sum(valuetype ExplicitThis.Large)
    calli explicit instance int32(class ExplicitThis.Target, valuetype ExplicitThis.Large)
    ldc.i4 111
    ceq
    ret
  }

  .method public static bool TestDefinitionDirect()
  {
    ldc.i4 37
    newobj instance void ExplicitThis.Target::.ctor(int32)
    ldc.i4 5
    call explicit instance int32 ExplicitThis.Target::AddExplicit(class ExplicitThis.Target, int32)
    ldc.i4 42
    ceq
    ret
  }

  .method public static bool TestDefinitionCalli()
  {
    ldc.i4 37
    newobj instance void ExplicitThis.Target::.ctor(int32)
    ldc.i4 5
    ldftn explicit instance int32 ExplicitThis.Target::AddExplicit(class ExplicitThis.Target, int32)
    calli explicit instance int32(class ExplicitThis.Target, int32)
    ldc.i4 42
    ceq
    ret
  }

  .method public static bool TestDefinitionInlined()
  {
    ldc.i4 47
    newobj instance void ExplicitThis.Target::.ctor(int32)
    ldc.i4 5
    call explicit instance int32 ExplicitThis.Target::SubtractExplicit(class ExplicitThis.Target, int32)
    ldc.i4 42
    ceq
    ret
  }

  .method public static bool TestDefinitionReturnBuffer()
  {
    .locals init (valuetype ExplicitThis.Large result)
    ldc.i4 37
    newobj instance void ExplicitThis.Target::.ctor(int32)
    ldc.i4 2
    call explicit instance valuetype ExplicitThis.Large ExplicitThis.Target::GetLargeExplicit(class ExplicitThis.Target, int32)
    stloc result
    ldloc result
    ldfld int32 ExplicitThis.Large::A
    ldc.i4 37
    bne.un fail
    ldloc result
    ldfld int32 ExplicitThis.Large::B
    ldc.i4 2
    bne.un fail
    ldc.i4.1
    ret
  fail:
    ldc.i4.0
    ret
  }

  .method public static bool TestValueType()
  {
    .locals init (valuetype ExplicitThis.ValueTarget target)
    ldloca target
    ldc.i4 30
    stfld int32 ExplicitThis.ValueTarget::Value
    ldloca target
    ldc.i4 12
    ldftn instance int32 ExplicitThis.ValueTarget::Add(int32)
    calli explicit instance int32(valuetype ExplicitThis.ValueTarget&, int32)
    ldc.i4 42
    ceq
    ret
  }
}

// The 'jmp' instruction: the method transfers control to a target with the same signature, which gets the same
// arguments (including the hidden ones) and whose return value is returned.
.class public value sealed Jmp.Large
{
  .field public int32 A
  .field public int32 B
  .field public int32 C
  .field public int32 D
}

.class public Jmp.JmpTest
{
  .field public int32 Value

  .method public specialname rtspecialname instance void .ctor(int32 'value')
  {
    ldarg.0
    call instance void [mscorlib]System.Object::.ctor()
    ldarg.0
    ldarg.1
    stfld int32 Jmp.JmpTest::Value
    ret
  }

  .method public static int32 StaticTarget(int32 a, int32 b) noinlining
  {
    ldarg.0
    ldc.i4 10
    mul
    ldarg.1
    add
    ret
  }

  .method public static int32 StaticSource(int32 a, int32 b) noinlining
  {
    jmp int32 Jmp.JmpTest::StaticTarget(int32, int32)
  }

  .method public static valuetype Jmp.Large LargeTarget(int32 a) noinlining
  {
    .locals init (valuetype Jmp.Large result)
    ldloca result
    ldarg.0
    stfld int32 Jmp.Large::A
    ldloca result
    ldc.i4 4
    stfld int32 Jmp.Large::D
    ldloc result
    ret
  }

  .method public static valuetype Jmp.Large LargeSource(int32 a) noinlining
  {
    jmp valuetype Jmp.Large Jmp.JmpTest::LargeTarget(int32)
  }

  .method public instance int32 InstanceTarget(int32 x) noinlining
  {
    ldarg.0
    ldfld int32 Jmp.JmpTest::Value
    ldarg.1
    add
    ret
  }

  .method public instance int32 InstanceSource(int32 x) noinlining
  {
    jmp instance int32 Jmp.JmpTest::InstanceTarget(int32)
  }

  .method public static string GenericTarget<T>(!!T 'value') noinlining
  {
    ldarg.0
    box !!T
    callvirt instance string [mscorlib]System.Object::ToString()
    ldtoken !!T
    call class [mscorlib]System.Type [mscorlib]System.Type::GetTypeFromHandle(valuetype [mscorlib]System.RuntimeTypeHandle)
    callvirt instance string [mscorlib]System.Reflection.MemberInfo::get_Name()
    call string [mscorlib]System.String::Concat(string, string)
    ret
  }

  .method public static string GenericSource<T>(!!T 'value') noinlining
  {
    jmp string Jmp.JmpTest::GenericTarget<!!T>(!!0)
  }

  .method public static bool TestStatic()
  {
    ldc.i4 4
    ldc.i4 2
    call int32 Jmp.JmpTest::StaticSource(int32, int32)
    ldc.i4 42
    ceq
    ret
  }

  .method public static bool TestReturnBuffer()
  {
    .locals init (valuetype Jmp.Large result)
    ldc.i4 37
    call valuetype Jmp.Large Jmp.JmpTest::LargeSource(int32)
    stloc result
    ldloc result
    ldfld int32 Jmp.Large::A
    ldc.i4 37
    bne.un fail
    ldloc result
    ldfld int32 Jmp.Large::D
    ldc.i4 4
    bne.un fail
    ldc.i4.1
    ret
  fail:
    ldc.i4.0
    ret
  }

  .method public static bool TestInstance()
  {
    ldc.i4 30
    newobj instance void Jmp.JmpTest::.ctor(int32)
    ldc.i4 12
    callvirt instance int32 Jmp.JmpTest::InstanceSource(int32)
    ldc.i4 42
    ceq
    ret
  }

  .method public static bool TestSharedGeneric()
  {
    ldstr "a"
    call string Jmp.JmpTest::GenericSource<string>(!!0)
    ldstr "aString"
    call bool [mscorlib]System.String::op_Equality(string, string)
    ret
  }
}
