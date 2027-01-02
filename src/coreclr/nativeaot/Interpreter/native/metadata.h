// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* Reads an assembly (ECMA-335): the sections of the file, the heaps, the tables and the bodies of methods. */
#include <stdint.h>
#include <stddef.h>

/* No headers of the C library, so that a compiler alone can build this. */
void* malloc(size_t size);
void* calloc(size_t count, size_t size);
void* realloc(void* old, size_t size);
void free(void* p);

enum { T_Module, T_TypeRef, T_TypeDef, T_FieldPtr, T_Field, T_MethodPtr, T_MethodDef, T_ParamPtr, T_Param, T_InterfaceImpl, T_MemberRef, T_Constant,
    T_CustomAttribute, T_FieldMarshal, T_DeclSecurity, T_ClassLayout, T_FieldLayout, T_StandAloneSig, T_EventMap, T_EventPtr, T_Event, T_PropertyMap,
    T_PropertyPtr, T_Property, T_MethodSemantics, T_MethodImpl, T_ModuleRef, T_TypeSpec, T_ImplMap, T_FieldRva, T_EncLog, T_EncMap, T_Assembly,
    T_AssemblyProcessor, T_AssemblyOS, T_AssemblyRef, T_AssemblyRefProcessor, T_AssemblyRefOS, T_File, T_ExportedType, T_ManifestResource,
    T_NestedClass, T_GenericParam, T_MethodSpec, T_GenericParamConstraint, T_Count };

typedef struct Metadata {
    const uint8_t* Image; uint32_t Length;
    const uint8_t* Sections; int SectionCount;
    const uint8_t *Strings, *Blobs, *UserStrings;
    uint32_t Rows[T_Count];
    const uint8_t* Tables[T_Count];
    uint8_t RowSize[T_Count];
    uint8_t ColumnAt[T_Count][9], ColumnSize[T_Count][9];
} Metadata;

typedef struct Body { const uint8_t* Il; uint32_t Length, LocalsToken; const uint8_t* Regions; int RegionCount, IsFat; } Body;
typedef struct Region { uint32_t Kind, TryStart, TryLength, HandlerStart, HandlerLength, Token; } Region;

static inline uint32_t read2(const uint8_t* p) { return p[0] | p[1] << 8; }
static inline uint32_t read4(const uint8_t* p) { uint32_t v; __builtin_memcpy(&v, p, 4); return v; }

static inline uint32_t meta_get(const Metadata* m, int table, uint32_t row, int column) {
    if (row == 0 || row > m->Rows[table]) return 0;
    const uint8_t* p = m->Tables[table] + (row - 1) * m->RowSize[table] + m->ColumnAt[table][column];
    return m->ColumnSize[table][column] == 2 ? read2(p) : read4(p);
}

/* A compressed number of a signature or blob. */
static inline uint32_t read_number(const uint8_t** at) {
    const uint8_t* p = *at;
    if (!(p[0] & 0x80)) { *at += 1; return p[0]; }
    if (!(p[0] & 0x40)) { *at += 2; return (p[0] & 0x3F) << 8 | p[1]; }
    *at += 4; return (uint32_t)(p[0] & 0x1F) << 24 | p[1] << 16 | p[2] << 8 | p[3];
}

Metadata* meta_open(const uint8_t* image, uint32_t length);
const uint8_t* meta_address(const Metadata* m, uint32_t rva);
const uint8_t* meta_blob(const Metadata* m, uint32_t index, uint32_t* length);
int meta_body(const Metadata* m, uint32_t rva, Body* body);
uint32_t meta_token(const Metadata* m, int table, uint32_t row, int column);
void meta_region(const Body* body, int index, Region* region);
