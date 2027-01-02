// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "metadata.h"

/* The columns of each table. A digit is a number of that size, S, G and B are indexes of the strings, GUIDs and blobs,
   a lower-case letter is an index of a table ('a' is table 0, '*' is GenericParam), and the other upper-case letters
   are an index of one of several tables, see "coded". */
static const char* const s_columns[T_Count] = {
    "2SGGG", "ISS", "4SSHeg", "e", "2SB", "g", "422SBi", "i", "22S", "cH", "JSB", "2KB", "LMB", "NB", "2OB", "24c", "4e", "B",
    "cu", "u", "2SH", "cx", "x", "2SB", "2gP", "cQQ", "S", "B", "2RS{", "4e", "44", "4", "422224BSS", "4", "444", "22224BSSB",
    "42", "4442", "4SB", "44SST", "44ST", "cc", "22US", "QB", "*H" };

static const struct { char Letter; uint8_t Bits, Count; int8_t Tables[22]; } s_coded[] = {
    { 'H', 2, 3, { T_TypeDef, T_TypeRef, T_TypeSpec } },
    { 'I', 2, 4, { T_Module, T_ModuleRef, T_AssemblyRef, T_TypeRef } },
    { 'J', 3, 5, { T_TypeDef, T_TypeRef, T_ModuleRef, T_MethodDef, T_TypeSpec } },
    { 'K', 2, 3, { T_Field, T_Param, T_Property } },
    { 'L', 5, 22, { T_MethodDef, T_Field, T_TypeRef, T_TypeDef, T_Param, T_InterfaceImpl, T_MemberRef, T_Module, T_DeclSecurity, T_Property, T_Event,
        T_StandAloneSig, T_ModuleRef, T_TypeSpec, T_Assembly, T_AssemblyRef, T_File, T_ExportedType, T_ManifestResource, T_GenericParam,
        T_GenericParamConstraint, T_MethodSpec } },
    { 'M', 3, 4, { -1, -1, T_MethodDef, T_MemberRef } },
    { 'N', 1, 2, { T_Field, T_Param } },
    { 'O', 2, 3, { T_TypeDef, T_MethodDef, T_Assembly } },
    { 'P', 1, 2, { T_Event, T_Property } },
    { 'Q', 1, 2, { T_MethodDef, T_MemberRef } },
    { 'R', 1, 2, { T_Field, T_MethodDef } },
    { 'T', 2, 3, { T_File, T_AssemblyRef, T_ExportedType } },
    { 'U', 1, 2, { T_TypeDef, T_MethodDef } },
};

static int find_coded(char letter) {
    for (int i = 0; i < (int)(sizeof(s_coded) / sizeof(s_coded[0])); i++) if (s_coded[i].Letter == letter) return i;
    return -1;
}

const uint8_t* meta_address(const Metadata* m, uint32_t rva) {
    for (int i = 0; i < m->SectionCount; i++) {
        const uint8_t* s = m->Sections + 40 * i;
        uint32_t start = read4(s + 12), size = read4(s + 16), file = read4(s + 20);
        if (rva >= start && rva - start < size && file <= m->Length && rva - start < m->Length - file) return m->Image + file + (rva - start);
    }
    return NULL;
}

const uint8_t* meta_blob(const Metadata* m, uint32_t index, uint32_t* length) {
    const uint8_t* p = m->Blobs + index;
    uint32_t size = read_number(&p);
    if (length != NULL) *length = size;
    return p;
}

/* Gets a coded index as a token, or 0 if it refers to nothing. */
uint32_t meta_token(const Metadata* m, int table, uint32_t row, int column) {
    uint32_t value = meta_get(m, table, row, column);
    int coded = find_coded(s_columns[table][column]);
    if (coded < 0) return value;
    uint32_t tag = value & ((1u << s_coded[coded].Bits) - 1);
    return value >> s_coded[coded].Bits != 0 && tag < s_coded[coded].Count && s_coded[coded].Tables[tag] >= 0 ? (uint32_t)s_coded[coded].Tables[tag] << 24 | value >> s_coded[coded].Bits : 0;
}

Metadata* meta_open(const uint8_t* image, uint32_t length) {
    if (length < 0x80) return NULL;
    uint32_t pe = read4(image + 0x3C);
    if (pe > length - 0x80 || read4(image + pe) != 0x4550) return NULL;
    Metadata* m = calloc(1, sizeof(Metadata));
    if (m == NULL) return NULL;
    m->Image = image; m->Length = length;
    const uint8_t* optional = image + pe + 24;
    m->SectionCount = read2(image + pe + 6);
    m->Sections = optional + read2(image + pe + 20);
    uint32_t cliRva = read4(optional + (read2(optional) == 0x20B ? 112 : 96) + 14 * 8);
    const uint8_t* cli = m->Sections + 40 * m->SectionCount <= image + length ? meta_address(m, cliRva) : NULL;
    const uint8_t* root = cli != NULL ? meta_address(m, read4(cli + 8)) : NULL;
    if (root == NULL || read4(root) != 0x424A5342) { free(m); return NULL; }

    const uint8_t* p = root + 16 + read4(root + 12);
    const uint8_t* tables = NULL;
    int count = read2(p + 2);
    p += 4;
    while (count-- > 0) {
        const uint8_t* data = root + read4(p);
        const char* name = (const char*)p + 8;
        if (name[1] == '~' || name[1] == '-') tables = data;
        else if (name[1] == 'S') m->Strings = data;
        else if (name[1] == 'B') m->Blobs = data;
        else if (name[1] == 'U') m->UserStrings = data;
        int used = 1;
        while (name[used - 1] != 0) used++;
        p += 8 + ((used + 3) & ~3);
    }
    if (tables == NULL) { free(m); return NULL; }

    int heapSizes = tables[6];
    uint64_t valid = read4(tables + 8) | (uint64_t)read4(tables + 12) << 32;
    p = tables + 24;
    for (int t = 0; t < 64; t++)
        if (valid >> t & 1) { if (t >= T_Count) { free(m); return NULL; } m->Rows[t] = read4(p); p += 4; }
    for (int t = 0; t < T_Count; t++) {
        int at = 0;
        for (int c = 0; s_columns[t][c] != 0; c++) {
            char letter = s_columns[t][c];
            int size;
            if (letter == '2' || letter == '4') size = letter - '0';
            else if (letter == 'S') size = heapSizes & 1 ? 4 : 2;
            else if (letter == 'G') size = heapSizes & 2 ? 4 : 2;
            else if (letter == 'B') size = heapSizes & 4 ? 4 : 2;
            else if (letter == '*') size = m->Rows[T_GenericParam] > 0xFFFF ? 4 : 2;
            else if (letter >= 'a') size = m->Rows[letter - 'a'] > 0xFFFF ? 4 : 2;
            else {
                int coded = find_coded(letter);
                size = 2;
                for (int i = 0; i < s_coded[coded].Count; i++)
                    if (s_coded[coded].Tables[i] >= 0 && m->Rows[s_coded[coded].Tables[i]] >= 1u << (16 - s_coded[coded].Bits)) size = 4;
            }
            m->ColumnAt[t][c] = (uint8_t)at;
            m->ColumnSize[t][c] = (uint8_t)size;
            at += size;
        }
        m->RowSize[t] = (uint8_t)at;
        m->Tables[t] = p;
        p += (size_t)at * m->Rows[t];
    }
    if (p > image + length) { free(m); return NULL; }
    return m;
}

/* The header of a method, its IL and where its exception clauses are. */
int meta_body(const Metadata* m, uint32_t rva, Body* body) {
    const uint8_t* p = meta_address(m, rva);
    body->LocalsToken = 0; body->Regions = NULL; body->RegionCount = body->IsFat = 0;
    if (p == NULL) return 0;
    if ((p[0] & 3) == 2) { body->Il = p + 1; body->Length = p[0] >> 2; return 1; }
    uint32_t flags = read2(p);
    body->Length = read4(p + 4);
    body->LocalsToken = read4(p + 8);
    body->Il = p + (flags >> 12) * 4;
    if (body->Length > m->Length) return 0;
    if (flags & 8) {
        const uint8_t* section = m->Image + ((body->Il + body->Length - m->Image + 3) & ~(ptrdiff_t)3);
        if (section[0] & 1) {
            body->IsFat = (section[0] & 0x40) != 0;
            body->RegionCount = body->IsFat ? (int)((read4(section) >> 8) / 24) : section[1] / 12;
            body->Regions = section + 4;
        }
    }
    return 1;
}

void meta_region(const Body* body, int index, Region* region) {
    const uint8_t* p = body->Regions + index * (body->IsFat ? 24 : 12);
    if (body->IsFat) {
        region->Kind = read4(p); region->TryStart = read4(p + 4); region->TryLength = read4(p + 8);
        region->HandlerStart = read4(p + 12); region->HandlerLength = read4(p + 16); region->Token = read4(p + 20);
    } else {
        region->Kind = read2(p); region->TryStart = read2(p + 2); region->TryLength = p[4];
        region->HandlerStart = read2(p + 5); region->HandlerLength = p[7]; region->Token = read4(p + 8);
    }
}

/* For the type system, which is in C#. */
uint32_t meta_rows(const Metadata* m, int table) { return m->Rows[table]; }
uint32_t meta_get_value(const Metadata* m, int table, uint32_t row, int column) { return meta_get(m, table, row, column); }
const uint8_t* meta_string(const Metadata* m, uint32_t index) { return m->Strings + index; }

/* The length is in characters of 16 bits. */
const uint8_t* meta_user_string(const Metadata* m, uint32_t index, uint32_t* length) {
    const uint8_t* p = m->UserStrings + index;
    *length = read_number(&p) / 2;
    return p;
}

/* The first row with at least this value in a column that the table is sorted by. */
static uint32_t lower_bound(const Metadata* m, int table, int column, uint32_t value) {
    uint32_t low = 1, high = m->Rows[table] + 1;
    while (low < high) {
        uint32_t middle = (low + high) / 2;
        if (meta_get(m, table, middle, column) < value) low = middle + 1; else high = middle;
    }
    return low;
}

uint32_t meta_find(const Metadata* m, int table, int column, uint32_t value, uint32_t* count) {
    uint32_t first = lower_bound(m, table, column, value), end = first;
    while (end <= m->Rows[table] && meta_get(m, table, end, column) == value) end++;
    *count = end - first;
    return first;
}

/* The type whose list of fields (column 4) or methods (column 5) has a row. */
uint32_t meta_owner(const Metadata* m, int column, uint32_t row) { return lower_bound(m, T_TypeDef, column, row + 1) - 1; }
