// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* What the type system in C# asks about an assembly that needs no objects of the runtime. */
#include "metadata.h"

int types_find(const Metadata* m, const char* name);
int types_field(const Metadata* m, uint32_t type, const Metadata* from, uint32_t token);
int types_has_attribute(const Metadata* m, uint32_t type, const char* name);

/* The start of "Internal.Runtime.MethodTable". The vtable and the interfaces follow, then the optional fields. */
typedef struct MethodTable {
    uint32_t Flags, BaseSize;
    const struct MethodTable* Related;
    uint16_t VtableSlots, Interfaces;
    uint32_t HashCode;
    const void* Slots[];
} MethodTable;

MethodTable* types_reserve(const MethodTable* object, const MethodTable* header, const uint8_t* map, int length, int skip, int slots);
void types_complete(MethodTable* table, const MethodTable* object, const void* const* vtable, int vtableSlots, const void* const* interfaces, int count, const uint16_t* dispatch, int entries);
MethodTable* types_array(const MethodTable* object, const MethodTable* pattern, const MethodTable* header, const uint8_t* map, int length);
