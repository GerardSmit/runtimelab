// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* The methods of interpreted types: their descriptions, the slots of the virtual ones, and the search for members,
   overrides and implementations of interface methods. */
#include "translate.h"

/* A covariant override: the slot "From" runs what the slot "To" does. */
typedef struct Alias { int From, To; } Alias;

/* The methods of one interpreted type. It does not change after "members_load", so threads can read it. */
typedef struct Members {
    const Metadata* Image;
    const Context* Context;             /* Of the type: for its signatures. */
    struct Members* Base;               /* Null if the base class is one of the app. */
    Type* Type;                         /* C# sets this. */
    Target* Methods;
    Target** Vtable;
    uint32_t Row;
    int FirstRow, Count, VtableCount;
    const uint8_t* ParentArgs;          /* The type arguments of a generic base class, in its signature. */
    int ParentCount, AliasCount;
    Alias* Aliases;
} Members;

typedef struct MemberCallbacks {
    Target* (*Declaration)(const Members* type, uint32_t token);            /* What a "MethodImpl" overrides. */
} MemberCallbacks;

Members* members_load(const Context* context, uint32_t type, Members* base, int isInterface);
int members_describe(Target* method);
Target* members_find(Members* type, const Context* context, uint32_t reference);
Target* members_named(const Members* type, const char* name, int count, int explicitToo);
Target* members_override(const Members* type, const Target* declared);
Target* members_override_host(const Members* type, const Target* declared, const MemberCallbacks* callbacks);
Target* members_implementation(Members* type, Target* declared, const MemberCallbacks* callbacks);
int members_can_override(const Members* type, const char* name);
void members_override_level(Members* type, Target* const* declared, int count, const MemberCallbacks* callbacks);
