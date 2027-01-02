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

  // Gives an interpreted type its type object, before anything asks for it.
  .method public hidebysig static void SetTypeInfo(valuetype [System.Runtime]System.RuntimeTypeHandle, string, string, string, string, int32, class [System.Runtime]System.Type, bool, string[], object[], bool) cil managed
  {
    .maxstack 12
    ldarg.0
    call class [System.Runtime]System.Type [System.Runtime]System.Type::GetTypeFromHandle(valuetype [System.Runtime]System.RuntimeTypeHandle)
    castclass [System.Private.CoreLib]System.RuntimeType
    ldarg.s 0
    ldarg.s 1
    ldarg.s 2
    ldarg.s 3
    ldarg.s 4
    ldarg.s 5
    ldarg.s 6
    ldarg.s 7
    ldarg.s 8
    ldarg.s 9
    ldarg.s 10
    newobj instance void NativeAot.Interpreter.InterpretedTypeInfo::.ctor(valuetype [System.Runtime]System.RuntimeTypeHandle, string, string, string, string, int32, class [System.Runtime]System.Type, bool, string[], object[], bool)
    ldc.i4.2 // GCHandleType.Normal
    call native int [System.Private.CoreLib]System.Runtime.RuntimeImports::RhHandleAlloc(object, valuetype [System.Runtime]System.Runtime.InteropServices.GCHandleType)
    stfld native int [System.Private.CoreLib]System.RuntimeType::_runtimeTypeInfoHandle
    ret
  }
}

// The type object of an interpreted type. The one of a compiled type reads the metadata in the app.
.class private auto ansi sealed beforefieldinit NativeAot.Interpreter.InterpretedTypeInfo extends [System.Private.CoreLib]System.Reflection.Runtime.TypeInfos.RuntimeTypeDefinitionTypeInfo
{
  .field private valuetype [System.Runtime]System.RuntimeTypeHandle _handle
  .field private string _name
  .field private string _namespace
  .field private string _fullName
  .field private string _assembly
  .field private int32 _attributes
  .field private class [System.Runtime]System.Type _declaringType
  .field private bool _isByRefLike
  .field private string[] _enumNames
  .field private object[] _enumValues
  .field private bool _isFlags

  .method public hidebysig specialname rtspecialname instance void .ctor(valuetype [System.Runtime]System.RuntimeTypeHandle, string, string, string, string, int32, class [System.Runtime]System.Type, bool, string[], object[], bool) cil managed
  {
    .maxstack 2
    ldarg.0
    call instance void [System.Private.CoreLib]System.Reflection.Runtime.TypeInfos.RuntimeTypeDefinitionTypeInfo::.ctor()
    ldarg.0
    ldarg.s 1
    stfld valuetype [System.Runtime]System.RuntimeTypeHandle NativeAot.Interpreter.InterpretedTypeInfo::_handle
    ldarg.0
    ldarg.s 2
    stfld string NativeAot.Interpreter.InterpretedTypeInfo::_name
    ldarg.0
    ldarg.s 3
    stfld string NativeAot.Interpreter.InterpretedTypeInfo::_namespace
    ldarg.0
    ldarg.s 4
    stfld string NativeAot.Interpreter.InterpretedTypeInfo::_fullName
    ldarg.0
    ldarg.s 5
    stfld string NativeAot.Interpreter.InterpretedTypeInfo::_assembly
    ldarg.0
    ldarg.s 6
    stfld int32 NativeAot.Interpreter.InterpretedTypeInfo::_attributes
    ldarg.0
    ldarg.s 7
    stfld class [System.Runtime]System.Type NativeAot.Interpreter.InterpretedTypeInfo::_declaringType
    ldarg.0
    ldarg.s 8
    stfld bool NativeAot.Interpreter.InterpretedTypeInfo::_isByRefLike
    ldarg.0
    ldarg.s 9
    stfld string[] NativeAot.Interpreter.InterpretedTypeInfo::_enumNames
    ldarg.0
    ldarg.s 10
    stfld object[] NativeAot.Interpreter.InterpretedTypeInfo::_enumValues
    ldarg.0
    ldarg.s 11
    stfld bool NativeAot.Interpreter.InterpretedTypeInfo::_isFlags
    ret
  }

  .method public hidebysig specialname virtual instance string get_Name() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld string NativeAot.Interpreter.InterpretedTypeInfo::_name
    ret
  }
  .method public hidebysig specialname virtual instance string get_Namespace() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld string NativeAot.Interpreter.InterpretedTypeInfo::_namespace
    ret
  }
  .method public hidebysig specialname virtual instance string get_FullName() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld string NativeAot.Interpreter.InterpretedTypeInfo::_fullName
    ret
  }
  .method public hidebysig specialname virtual instance class [System.Runtime]System.Reflection.Assembly get_Assembly() cil managed
  {
    .maxstack 2
    ldstr "The assembly of an interpreted type is not available to reflection."
    newobj instance void [System.Runtime]System.NotSupportedException::.ctor(string)
    throw
  }
  .method public hidebysig specialname virtual instance bool get_ContainsGenericParameters() cil managed
  {
    .maxstack 2
    ldc.i4.0
    ret
  }
  .method public hidebysig specialname virtual instance bool get_IsByRefLike() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld bool NativeAot.Interpreter.InterpretedTypeInfo::_isByRefLike
    ret
  }
  .method public hidebysig specialname virtual instance class [System.Runtime]System.Collections.Generic.IEnumerable`1<class [System.Runtime]System.Reflection.CustomAttributeData> get_CustomAttributes() cil managed
  {
    .maxstack 2
    call !!0[] [System.Runtime]System.Array::Empty<class [System.Runtime]System.Reflection.CustomAttributeData>()
    ret
  }
  .method public hidebysig specialname virtual instance int32 get_MetadataToken() cil managed
  {
    .maxstack 2
    ldc.i4.0
    ret
  }
  .method public hidebysig specialname virtual instance class [System.Runtime]System.Runtime.InteropServices.StructLayoutAttribute get_StructLayoutAttribute() cil managed
  {
    .maxstack 2
    ldnull
    ret
  }
  .method public hidebysig specialname virtual instance valuetype [System.Runtime]System.Reflection.TypeAttributes get_Attributes() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld int32 NativeAot.Interpreter.InterpretedTypeInfo::_attributes
    ret
  }
  .method assembly hidebysig specialname virtual instance class [System.Private.CoreLib]System.Reflection.Runtime.TypeInfos.RuntimeTypeInfo get_InternalDeclaringType() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld class [System.Runtime]System.Type NativeAot.Interpreter.InterpretedTypeInfo::_declaringType
    dup
    brfalse.s NONE
    castclass [System.Private.CoreLib]System.RuntimeType
    call instance class [System.Private.CoreLib]System.Reflection.Runtime.TypeInfos.RuntimeTypeInfo [System.Private.CoreLib]System.RuntimeType::GetRuntimeTypeInfo()
    ret
  NONE:
    pop
    ldnull
    ret
  }
  .method assembly hidebysig specialname virtual instance string get_InternalFullNameOfAssembly() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld string NativeAot.Interpreter.InterpretedTypeInfo::_assembly
    ret
  }
  .method assembly hidebysig specialname virtual instance valuetype [System.Runtime]System.RuntimeTypeHandle get_InternalTypeHandleIfAvailable() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld valuetype [System.Runtime]System.RuntimeTypeHandle NativeAot.Interpreter.InterpretedTypeInfo::_handle
    ret
  }
  .method public hidebysig virtual instance string ToString() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld string NativeAot.Interpreter.InterpretedTypeInfo::_fullName
    ret
  }
  .method public hidebysig virtual instance int32 GetHashCode() cil managed
  {
    .maxstack 2
    ldarg.0
    ldfld string NativeAot.Interpreter.InterpretedTypeInfo::_fullName
    callvirt instance int32 [System.Runtime]System.Object::GetHashCode()
    ret
  }
  .method assembly hidebysig virtual instance void GetEnumValuesAndNames([out] string[]& names, [out] object[]& values, [out] bool& isFlags) cil managed
  {
    .maxstack 2
    ldarg.1
    ldarg.0
    ldfld string[] NativeAot.Interpreter.InterpretedTypeInfo::_enumNames
    callvirt instance object [System.Runtime]System.Array::Clone()
    castclass string[]
    stind.ref
    ldarg.2
    ldarg.0
    ldfld object[] NativeAot.Interpreter.InterpretedTypeInfo::_enumValues
    callvirt instance object [System.Runtime]System.Array::Clone()
    castclass object[]
    stind.ref
    ldarg.3
    ldarg.0
    ldfld bool NativeAot.Interpreter.InterpretedTypeInfo::_isFlags
    stind.i1
    ret
  }
}
