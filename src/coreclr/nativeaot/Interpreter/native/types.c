// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "types.h"

const uint8_t* meta_string(const Metadata* m, uint32_t index);
uint32_t meta_find(const Metadata* m, int table, int column, uint32_t value, uint32_t* count);
uint32_t meta_owner(const Metadata* m, int column, uint32_t row);

/* Takes a part off the end of a name. */
static int cut(const char* name, int* length, const uint8_t* part) {
    int size = (int)__builtin_strlen((const char*)part);
    if (size > *length || __builtin_memcmp(name + *length - size, part, size) != 0) return 0;
    *length -= size;
    return 1;
}

/* Whether a definition or reference is the type "Namespace.Outer+Name". It makes no string. */
int types_is_named(const Metadata* m, uint32_t token, const char* name, int length) {
    int table = token >> 24;
    uint32_t row = token & 0xFFFFFF, outer = 0, count;
    if (table == T_TypeDef) {
        uint32_t nested = meta_find(m, T_NestedClass, 0, row, &count);
        if (count != 0) outer = (uint32_t)T_TypeDef << 24 | meta_get(m, T_NestedClass, nested, 1);
    } else if (table == T_TypeRef) {
        uint32_t scope = meta_token(m, T_TypeRef, row, 0);
        if (scope >> 24 == T_TypeRef) outer = scope;
    } else
        return 0;
    if (!cut(name, &length, meta_string(m, meta_get(m, table, row, 1)))) return 0;
    if (outer != 0) return length > 0 && name[length - 1] == '+' && types_is_named(m, outer, name, length - 1);
    const uint8_t* space = meta_string(m, meta_get(m, table, row, 2));
    if (*space == 0) return length == 0;
    if (length == 0 || name[--length] != '.') return 0;
    return cut(name, &length, space) && length == 0;
}

/* The row of the type with a name, or 0. */
int types_find(const Metadata* m, const char* name) {
    int length = (int)__builtin_strlen(name);
    for (uint32_t row = 1; row <= m->Rows[T_TypeDef]; row++)
        if (types_is_named(m, (uint32_t)T_TypeDef << 24 | row, name, length)) return (int)row;
    return 0;
}

int types_has_attribute(const Metadata* m, uint32_t type, const char* name) {
    uint32_t count, row = meta_find(m, T_CustomAttribute, 0, type << 5 | 3, &count);
    for (; count != 0; count--, row++) {
        uint32_t constructor = meta_token(m, T_CustomAttribute, row, 1), index = constructor & 0xFFFFFF;
        uint32_t parent = constructor >> 24 == T_MemberRef ? meta_token(m, T_MemberRef, index, 0) : (uint32_t)T_TypeDef << 24 | meta_owner(m, 5, index);
        if (types_is_named(m, parent, name, (int)__builtin_strlen(name))) return 1;
    }
    return 0;
}

/* ---- Method tables of interpreted types ---- */

#define PTR ((int)sizeof(void*))
enum { HasDispatchMap = 0x00040000, IsDynamic = 0x00080000, HasPointers = 0x01000000 };

/* The GC description is in front of the table. */
static MethodTable* new_table(int descriptor, int slots) {
    int before = (descriptor + 7) & ~7;
    uint8_t* memory = calloc(1, before + sizeof(MethodTable) + PTR * (slots + 6));
    return (MethodTable*)(memory + before);
}

/* What comes after the interfaces. The module is that of "object", whose pointer to it can be relative. */
static void write_fields(MethodTable* table, const MethodTable* object, void* writable, const void* dispatch) {
    const void* const* first = object->Slots + object->VtableSlots + object->Interfaces;
    const void* module = *first;
    if (PTR == 8 && !(object->Flags & IsDynamic)) module = (const uint8_t*)first + *(const int*)first;
    const void** field = table->Slots + table->VtableSlots + table->Interfaces;
    *field++ = module;
    *field++ = writable;
    if (dispatch != NULL) *field++ = dispatch;
    *field++ = object;     /* The template. It is only used to make further types from this one. */
    *field = 0;            /* DynamicTypeFlags */
}

/* The table of a class or struct, without its vtable and interfaces. "map" says which words of the value or object
   hold references, "skip" is the size of what a box has in front of the value. */
MethodTable* types_reserve(const MethodTable* object, const MethodTable* header, const uint8_t* map, int length, int skip, int slots) {
    int series = 0;
    for (int i = 0; i < length; i++)
        if (map[i] && (i == 0 || !map[i - 1])) series++;
    MethodTable* table = new_table(series == 0 ? 0 : (1 + 2 * series) * PTR, slots);
    *table = *header;
    if (series != 0) {
        table->Flags |= HasPointers;
        intptr_t* d = (intptr_t*)table;
        *--d = series;
        for (int end = length; end > 0; end--) {
            if (!map[end - 1]) continue;
            int first = end - 1;
            while (first > 0 && map[first - 1]) first--;
            *--d = first * PTR + skip;
            *--d = (end - first) * PTR - (intptr_t)header->BaseSize;
            end = first;
        }
    }
    write_fields(table, object, calloc(1, 8), NULL);
    return table;
}

/* Adds the vtable, the interfaces and the dispatch map, whose entries are three numbers. */
void types_complete(MethodTable* table, const MethodTable* object, const void* const* vtable, int vtableSlots, const void* const* interfaces, int count,
    const uint16_t* dispatch, int entries) {
    /* The fields move, because they come after the vtable and the interfaces. */
    void* writable = (void*)table->Slots[table->VtableSlots + table->Interfaces + 1];
    table->VtableSlots = (uint16_t)vtableSlots;
    table->Interfaces = (uint16_t)count;
    for (int i = 0; i < vtableSlots; i++) table->Slots[i] = vtable[i];
    for (int i = 0; i < count; i++) table->Slots[vtableSlots + i] = interfaces[i];
    uint16_t* map = NULL;
    if (entries != 0) {
        table->Flags |= HasDispatchMap;
        map = calloc(4 + 3 * entries, sizeof(uint16_t));
        map[0] = (uint16_t)entries;
        __builtin_memcpy(map + 4, dispatch, 3 * entries * sizeof(uint16_t));
    }
    write_fields(table, object, writable, map);
}

/* The table of an array of structs, from that of another array. "header" has the flags to add, the size of an element
   as the low bits of them, the element type and the hash code. */
MethodTable* types_array(const MethodTable* object, const MethodTable* pattern, const MethodTable* header, const uint8_t* map, int length) {
    /* Runs of words without references, then with them. */
    struct Run { int Skip, Count; }* runs = malloc((length / 2 + 2) * sizeof(*runs));
    int count = 0;
    for (int i = 0; i < length;) {
        int start = i;
        while (i < length && !map[i]) i++;
        int first = i;
        while (i < length && map[i]) i++;
        runs[count++] = (struct Run){ first - start, i - first };
    }
    int leading = 0;
    if (count != 0) {
        leading = runs[0].Skip;
        int trailing = runs[count - 1].Count == 0 ? runs[count - 1].Skip : 0;
        if (trailing != 0) count--;
        /* The GC goes over the elements without a break, so what comes after the last reference is the end of one
           element and the start of the next. */
        for (int i = 0; i < count; i++) runs[i].Skip = i + 1 < count ? runs[i + 1].Skip : trailing + leading;
    }

    int slots = pattern->VtableSlots + pattern->Interfaces;
    MethodTable* table = new_table(count == 0 ? 0 : (2 + count) * PTR, slots);
    *table = *pattern;
    table->Flags = (pattern->Flags & ~(0xFFFFu | HasDispatchMap | HasPointers)) | IsDynamic | header->Flags | (count == 0 ? 0 : HasPointers);
    table->Related = header->Related;
    table->HashCode = header->HashCode;
    for (int i = 0; i < slots; i++) table->Slots[i] = pattern->Slots[i];
    write_fields(table, object, calloc(1, 8), NULL);
    if (count != 0) {
        intptr_t* d = (intptr_t*)table;
        *--d = -count;
        *--d = (2 + leading) * PTR;
        for (int i = 0; i < count; i++) {
            uintptr_t run = (uintptr_t)runs[i].Count | (uintptr_t)(runs[i].Skip * PTR) << (4 * PTR);
            *--d = (intptr_t)run;
        }
    }
    free(runs);
    return table;
}

/* The index of the field that a token of "from" means among those of a type that are not constants, or -1. */
int types_field(const Metadata* m, uint32_t type, const Metadata* from, uint32_t token) {
    uint32_t end = type == m->Rows[T_TypeDef] ? m->Rows[T_Field] + 1 : meta_get(m, T_TypeDef, type + 1, 4);
    int isDefinition = token >> 24 == T_Field, index = 0;
    const char* name = (const char*)meta_string(from, meta_get(from, token >> 24, token & 0xFFFFFF, 1));
    for (uint32_t row = meta_get(m, T_TypeDef, type, 4); row < end; row++) {
        if (meta_get(m, T_Field, row, 0) & 0x40) continue;
        if (isDefinition ? row == (token & 0xFFFFFF) : __builtin_strcmp((const char*)meta_string(m, meta_get(m, T_Field, row, 1)), name) == 0) return index;
        index++;
    }
    return -1;
}
