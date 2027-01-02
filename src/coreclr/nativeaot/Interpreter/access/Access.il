// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// What "UnsafeAccessor" cannot do, because the types are internal structs. Code in System.Private.CoreLib would not need this.

.assembly extern System.Runtime { .publickeytoken = (B0 3F 5F 7F 11 D5 0A 3A) .ver 11:0:0:0 }
.assembly extern System.Private.CoreLib { .publickeytoken = (7C EC 85 D7 BE A7 79 8E) }
.assembly NativeAot.Interpreter.Access { }
.module NativeAot.Interpreter.Access.dll

.class public abstract sealed beforefieldinit NativeAot.Interpreter.Access extends [System.Runtime]System.Object
{
  // Gets the invoker of a constructor, also if its class is abstract. C# has to call this
  // through "UnsafeAccessor" too: it cannot use an assembly that refers to System.Private.CoreLib.
  .method public hidebysig static object GetConstructorInvoker(class [System.Runtime]System.Reflection.ConstructorInfo ctor) cil managed
  {
    .maxstack 4
    .locals init (class [System.Runtime]System.Exception failure)
    ldarg.0
    castclass class [System.Private.CoreLib]System.Reflection.Runtime.MethodInfos.RuntimePlainConstructorInfo`1<valuetype [System.Private.CoreLib]System.Reflection.Runtime.MethodInfos.NativeFormat.NativeFormatMethodCommon>
    ldflda !0 class [System.Private.CoreLib]System.Reflection.Runtime.MethodInfos.RuntimePlainConstructorInfo`1<valuetype [System.Private.CoreLib]System.Reflection.Runtime.MethodInfos.NativeFormat.NativeFormatMethodCommon>::_common
    ldc.i4.0
    newarr [System.Private.CoreLib]System.Reflection.Runtime.TypeInfos.RuntimeTypeInfo
    ldarg.0
    ldloca.s failure
    call instance class [System.Private.CoreLib]Internal.Reflection.Core.Execution.MethodBaseInvoker [System.Private.CoreLib]System.Reflection.Runtime.MethodInfos.NativeFormat.NativeFormatMethodCommon::GetUncachedMethodInvoker(class [System.Private.CoreLib]System.Reflection.Runtime.TypeInfos.RuntimeTypeInfo[], class [System.Private.CoreLib]System.Reflection.MemberInfo, class [System.Private.CoreLib]System.Exception&)
    ret
  }
}
