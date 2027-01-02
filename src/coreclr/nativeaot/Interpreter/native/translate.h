// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* What the translator knows about types and members. C# fills these once for each, in "NativeTranslator.cs", and they
   never move. "Handle" is the number of the C# object. */
#include "metadata.h"

enum { Void, I1, U1, I2, U2, I4, U4, I8, U8, I, U, R4, R8, Ref, ByRef, Struct };

enum { TypeValue = 1, TypeInterpreted = 2, TypeInterface = 4, TypeParameter = 8, TypeNullable = 16, TypeLoaded = 32, TypeCctorDone = 64, TypeHasReferences = 128 };
typedef struct Type { int What, Kind, Flags, Size, Align, Handle, RuntimeHandle; struct Type *Element, *ByRefOf, *ArrayOf; void* Table; } Type;

enum { FieldStatic = 1, FieldHost = 2, FieldInitOnly = 4 };
typedef struct Field { int What, Flags, Offset, Handle; Type *Owner, *Type; void *Address, *Reference; int RvaSize; } Field;

enum { MethodStatic = 1, MethodVirtual = 2, MethodHost = 4, MethodDispatch = 8, MethodInvoke = 16, MethodCallable = 32, MethodCctor = 64,
    MethodNoInline = 128, MethodString = 256 };
enum { NoIntrinsic, TypeFromHandle, InitializeArray, CreateSpan, ConstantResult, GetChars, GetLength, ObjectCtor, MathSqrt };
typedef struct Context { const Metadata* Image; int Handle, TypeArgCount, MethodArgCount; Type **TypeArgs, **MethodArgs; struct Cached* Cache; int CacheSize, CacheCount, IsLibrary; } Context;
typedef struct Target {
    int What, Flags, Handle, Id;
    Type *Owner, *Return, **Parameters;
    int Count;
    int Shape, CallInfo, Key, Intrinsic, IntrinsicValue;    /* Compiled methods. */
    void* Code;
    Context* Context;                                       /* Interpreted ones. */
    uint32_t Rva;
    /* The methods of interpreted types have these from "members.c"; of the others, only one of the app has a name. */
    uint32_t Row;
    int Attributes, Slot, Arity, IsOverride;
    struct Members* Declaring;
    const char* Name;
    const uint8_t* Signature;
    struct Target* Overrides;                               /* The method of the app that it overrides. */
} Target;

enum { IsType = 1, IsField, IsInterpretedMethod, IsHostMethod, IsArrayMethod, IsAsyncCall, IsDelegateConstructor };
/* An array method has the array as its owner, and in "Intrinsic" whether it is "Get" (0), "Set" (1) or "Address" (2). */

enum { UseType, UseMethod, UseField, UseString, UseToken };
enum { MakeFunctionReference, MakePointerSignature, MakeUnsupported, MakeNoCode, MakeStaticAddressOfApp, MakeInvalid, MakeNoPointer };
typedef struct Callbacks {
    void* (*Resolve)(const Context* context, int use, uint32_t token);  /* A string gives its handle. */
    int (*Load)(Type* type);                                            /* Fills the size and the flags. */
    void* (*Table)(Type* type);
    Type* (*Derive)(Type* type, int rank);                              /* 0: by reference, -100: a pointer. */
    Type* (*Instantiate)(Type* type, Type** args, int count);
    Type* (*Parameter)(int index);                                      /* A type parameter without a value. */
    Target* (*FindOverride)(Type* type, Target* declared);
    void* (*FindUnboxed)(Type* type, Target* declared);
    int (*Make)(int what, void* of, int value);                         /* Gives a handle. */
    int (*RuntimeType)(Type* type);
    int (*StaticStructs)(Type* type);
    void* (*FunctionPointer)(Target* target);
} Callbacks;

enum { KnownVoid, KnownSByte, KnownByte, KnownInt16, KnownUInt16, KnownInt32, KnownUInt32, KnownInt64, KnownUInt64, KnownIntPtr, KnownUIntPtr,
    KnownSingle, KnownDouble, KnownObject, KnownString, KnownBoolean, KnownChar, KnownException, KnownType, KnownRuntimeTypeHandle, KnownCount };

typedef struct Clause { int Kind, TryStart, TryEnd, HandlerStart, HandlerEnd, FilterStart, Handler, Filter, Slot, StackSlot; Type* CatchType; void* CatchTable; } Clause;
typedef struct Result {
    int *Code, *Data, *ArgOffsets; Clause* Clauses;
    int CodeSize, DataCount, ArgCount, ClauseCount, FrameSize, LinkOffset, ArgsSize, ZeroStart, ZeroSize, RegionSlot, IsLeaf, Error;
} Result;
