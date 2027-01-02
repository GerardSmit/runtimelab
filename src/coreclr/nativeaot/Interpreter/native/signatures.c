// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* Loads types as far as the file and the descriptions of types in C go: signatures, the kind of a definition, the
   layout of its fields and its constants. Objects of types are in C#, which is asked for each only once. */
#include "translate.h"
#include "signatures.h"

#define null NULL
#define PTR ((int)sizeof(void*))

const uint8_t* meta_string(const Metadata* m, uint32_t index);
uint32_t meta_find(const Metadata* m, int table, int column, uint32_t value, uint32_t* count);
int types_is_named(const Metadata* m, uint32_t token, const char* name, int length);
int types_has_attribute(const Metadata* m, uint32_t type, const char* name);

static Callbacks cb;
static Type* known[KnownCount];
static int* error;

void sig_init(const Callbacks* callbacks, Type** types, int* failed) {
    cb = *callbacks;
    for (int i = 0; i < KnownCount; i++) known[i] = types[i];
    error = failed;
}

/* ---- Types of tokens ---- */

/* The type of each definition and reference that was looked up, which is the same in every context. */
typedef struct Found { const Metadata* Image; uint32_t Token; Type* Type; } Found;
static Found* s_found;
static uint32_t s_count, s_size;

static Found* find_slot(Found* table, uint32_t size, const Metadata* image, uint32_t token) {
    for (uint32_t i = (token ^ (uint32_t)(uintptr_t)image) * 0x9E3779B1u;; i++) {
        Found* f = &table[i & (size - 1)];
        if (f->Type == null || (f->Token == token && f->Image == image)) return f;
    }
}

static Type* type_of_token(const Context* context, uint32_t token) {
    uint32_t length;
    if (token >> 24 == T_TypeSpec) {
        const uint8_t* p = meta_blob(context->Image, meta_get(context->Image, T_TypeSpec, token & 0xFFFFFF, 0), &length);
        return sig_type(context, &p);
    }
    if (s_size != 0) {
        Found* f = find_slot(s_found, s_size, context->Image, token);
        if (f->Type != null) return f->Type;
    }
    Type* type = cb.Resolve(context, UseType, token);
    if (type == null) return known[KnownObject];
    /* The callback can have added more. */
    if (s_count * 2 >= s_size) {
        uint32_t size = s_size == 0 ? 64 : s_size * 2;
        Found* table = calloc(size, sizeof(Found));
        for (uint32_t i = 0; i < s_size; i++)
            if (s_found[i].Type != null) *find_slot(table, size, s_found[i].Image, s_found[i].Token) = s_found[i];
        free(s_found);
        s_found = table; s_size = size;
    }
    Found* f = find_slot(s_found, s_size, context->Image, token);
    if (f->Type == null) s_count++;
    *f = (Found){ context->Image, token, type };
    return type;
}

/* ---- Signatures ---- */

Type* sig_type(const Context* context, const uint8_t** p) {
    static const uint8_t s_primitives[] = { KnownVoid, KnownVoid, KnownBoolean, KnownChar, KnownSByte, KnownByte, KnownInt16, KnownUInt16, KnownInt32, KnownUInt32,
        KnownInt64, KnownUInt64, KnownSingle, KnownDouble, KnownString };
    Type* result;
    while (1) {
        int element = *(*p)++;
        switch (element) {
            case 0x1F: case 0x20: read_number(p); continue;     /* Modifiers. */
            case 0x41: case 0x45: continue;                     /* The start of "...", and pinned. */
            case 0x0F: result = cb.Derive(sig_type(context, p), -100); break;
            case 0x10: {
                Type* of = sig_type(context, p);
                result = of->ByRefOf != null ? of->ByRefOf : (of->ByRefOf = cb.Derive(of, 0));
                break;
            }
            case 0x1D: {
                Type* of = sig_type(context, p);
                result = of->ArrayOf != null ? of->ArrayOf : (of->ArrayOf = cb.Derive(of, 1));
                break;
            }
            case 0x11: case 0x12: {
                uint32_t value = read_number(p);
                static const uint8_t s_tables[] = { T_TypeDef, T_TypeRef, T_TypeSpec, 0 };
                return type_of_token(context, (uint32_t)s_tables[value & 3] << 24 | value >> 2);
            }
            case 0x13: { int i = (int)read_number(p); if (i < context->TypeArgCount) return context->TypeArgs[i]; result = cb.Parameter(1000 + i); break; }
            case 0x1E: { int i = (int)read_number(p); if (i < context->MethodArgCount) return context->MethodArgs[i]; result = cb.Parameter(i); break; }
            case 0x14: {
                Type* of = sig_type(context, p);
                int rank = (int)read_number(p);
                for (int i = 0; i < 2; i++) for (int n = (int)read_number(p); n > 0; n--) read_number(p);
                result = cb.Derive(of, -rank);
                break;
            }
            case 0x15: {
                Type* of = sig_type(context, p);
                uint32_t count = read_number(p);
                if (count > 0xFFF) goto invalid;
                Type** args = __builtin_alloca(count * sizeof(Type*));
                for (uint32_t i = 0; i < count; i++) args[i] = sig_type(context, p);
                result = *error ? null : cb.Instantiate(of, args, (int)count);
                break;
            }
            case 0x1B: {
                int header = *(*p)++;
                if (header & 0x10) read_number(p);
                for (int n = (int)read_number(p) + 1; n > 0; n--) sig_type(context, p);
                result = cb.Derive(known[KnownVoid], -100);
                break;
            }
            case 0x18: return known[KnownIntPtr];
            case 0x19: return known[KnownUIntPtr];
            case 0x1C: return known[KnownObject];
            default:
                if (element != 0 && element < (int)sizeof(s_primitives)) return known[s_primitives[element]];
            invalid:
                if (!*error) *error = cb.Make(MakeInvalid, null, 0);
                return known[KnownObject];
        }
        return result != null ? result : known[KnownObject];
    }
}

/* A signature for C#: a type (0), a field (1), a method (2), whose result comes first, or the arguments of a
   method (3). Returns the number of types, which C# frees. */
int sig_read(const Context* context, const uint8_t* p, int what, Type*** types, int* generics) {
    int count = 1;
    *generics = 0;
    if (what == 1) p++;
    else if (what == 2) {
        if (*p++ & 0x10) *generics = (int)read_number(&p);
        count = (int)read_number(&p) + 1;
    } else if (what == 3) {
        p++;
        count = (int)read_number(&p);
    }
    *types = malloc((count + 1) * sizeof(Type*));
    for (int i = 0; i < count; i++) (*types)[i] = sig_type(context, &p);
    return count;
}

/* A translation that waits for this has an error of its own. */
static int failure;
int sig_error(void) { int result = failure; failure = 0; return result; }

Type** sig_method(const Context* context, const uint8_t* signature) {
    Type** types;
    int generics, outer = *error;
    *error = 0;
    sig_read(context, signature, 2, &types, &generics);
    int failed = *error;
    *error = outer;
    if (failed == 0) return types;
    free(types);
    if (failure == 0) failure = failed;
    return null;
}

int sig_same(const Context* a, uint32_t x, const Context* b, uint32_t y) {
    /* The library has its own "List" and such, which stand in for those of the app. */
    if (a->IsLibrary || b->IsLibrary) return 1;
    int outer = *error;
    *error = 0;
    /* If one cannot be loaded, the name has to do. */
    int same = type_of_token(a, x) == type_of_token(b, y) || *error != 0;
    *error = outer;
    return same;
}

/* ---- Definitions ---- */

enum { IsInterface = 0x100, IsEnum = 0x200, IsByRefLike = 0x400 };

/* The kind of a type definition, and the flags above. */
int types_describe(const Metadata* m, uint32_t type) {
    int flags = meta_get(m, T_TypeDef, type, 0) & 0x20 ? IsInterface : 0;
    uint32_t base = meta_token(m, T_TypeDef, type, 3);
    if (base == 0 || base >> 24 == T_TypeSpec) return flags | Ref;
    if (types_is_named(m, base, "System.ValueType", 16))
        return flags | Struct | (types_has_attribute(m, type, "System.Runtime.CompilerServices.IsByRefLikeAttribute") ? IsByRefLike : 0);
    if (!types_is_named(m, base, "System.Enum", 11)) return flags | Ref;

    /* An enum is the number that its only instance field is. By the element type, from "bool". */
    static const uint8_t s_kinds[] = { U1, U2, I1, U1, I2, U2, I4, U4, I8, U8, R4, R8 };
    uint32_t end = type == m->Rows[T_TypeDef] ? m->Rows[T_Field] + 1 : meta_get(m, T_TypeDef, type + 1, 4), length;
    for (uint32_t field = meta_get(m, T_TypeDef, type, 4); field < end; field++) {
        if (meta_get(m, T_Field, field, 0) & 0x10) continue;    /* Static. */
        int element = meta_blob(m, meta_get(m, T_Field, field, 2), &length)[1];
        int kind = element >= 2 && element <= 0x0D ? s_kinds[element - 2] : element == 0x18 ? I : element == 0x19 ? U : I4;
        return flags | IsEnum | kind;
    }
    return flags | IsEnum | I4;
}

/* The value of a literal field as a number. Returns false for other fields. */
int types_constant(const Metadata* m, uint32_t field, uint64_t* value) {
    uint32_t count, length;
    if (!(meta_get(m, T_Field, field, 0) & 0x40)) return 0;
    uint32_t row = meta_find(m, T_Constant, 1, field << 2, &count);
    *value = 0;
    if (count != 0) {
        const uint8_t* blob = meta_blob(m, meta_get(m, T_Constant, row, 2), &length);
        __builtin_memcpy(value, blob, length < 8 ? length : 8);
    }
    return 1;
}

/* ---- Layout of fields ---- */

/* Keep in sync with "Metadata.cs". "Size", "Align" and "Map" are those of the type of an instance field. */
typedef struct FieldPlace { int Row, Kind, Size, Align, Offset, StaticIndex, Rva, IsStatic; const uint8_t* Map; void* Address; Type* Type; } FieldPlace;
/* "Start" is where the fields of a class begin; "HostBase" or "BaseMap" say where the base has references. */
typedef struct Layout { int IsValue, Start, End, Align, Size, StaticRefs, BaseWords; const uint8_t* BaseMap; const uint32_t* HostBase; uint8_t* Map; } Layout;

/* Marks the words that hold references in the GC description of a method table: flags, then the size of an object. */
static void read_map(const uint32_t* table, uint8_t* map) {
    if (!(table[0] & 0x01000000)) return;
    const intptr_t* d = (const intptr_t*)table - 1;
    for (intptr_t series = *d; series > 0; series--) {
        intptr_t offset = *--d, size = *--d + (intptr_t)table[1];
        for (intptr_t word = offset / PTR; word < (offset + size) / PTR; word++) map[word] = 1;
    }
}

/* The size, the alignment and the GC words of a compiled value type. */
uint8_t* types_host_value(const uint32_t* table, int* size, int* align) {
    *size = (int)table[1] - 2 * PTR - (int)((table[0] & 0xE0) >> 5);
    uint8_t* map = null;
    if (table[0] & 0x01000000) {
        uint8_t* object = calloc(table[1] / PTR + 1, 1);
        read_map(table, object);
        int words = (*size + PTR - 1) / PTR;
        map = malloc(words);
        __builtin_memcpy(map, object + 1, words);
        free(object);
    }
    *align = map != null ? PTR : (*size & -*size) < 8 ? *size & -*size : 8;
    if ((int)table[0] >= 0 && (table[0] & 0x1000)) *align = 8;
    return map;
}

/* The fields of a type that are not constants, with their types. C# frees them. */
int sig_fields(const Context* context, uint32_t type, FieldPlace** fields) {
    const Metadata* m = context->Image;
    uint32_t first = meta_get(m, T_TypeDef, type, 4), end = type == m->Rows[T_TypeDef] ? m->Rows[T_Field] + 1 : meta_get(m, T_TypeDef, type + 1, 4);
    int count = 0;
    *fields = calloc(end - first + 1, sizeof(FieldPlace));
    for (uint32_t row = first; row < end; row++) {
        uint32_t attributes = meta_get(m, T_Field, row, 0);
        if (attributes & 0x40) continue;
        const uint8_t* p = meta_blob(m, meta_get(m, T_Field, row, 2), NULL) + 1;
        Type* of = sig_type(context, &p);
        (*fields)[count++] = (FieldPlace){ .Row = (int)row, .Kind = of->Kind, .IsStatic = (attributes & 0x10) != 0, .Type = of };
    }
    return count;
}

void types_layout(const Metadata* m, uint32_t type, FieldPlace* fields, int count, Layout* layout) {
    uint32_t rows, pack = 0, minimum = 0, first = meta_find(m, T_ClassLayout, 2, type, &rows);
    if (rows != 0) { pack = meta_get(m, T_ClassLayout, first, 0); minimum = meta_get(m, T_ClassLayout, first, 1); }
    if (pack == 0) pack = 8;
    int isExplicit = (meta_get(m, T_TypeDef, type, 0) & 0x18) == 0x10, end = layout->Start, align = 1;
    for (FieldPlace* f = fields; f < fields + count; f++) {
        uint32_t attributes = meta_get(m, T_Field, f->Row, 0);
        f->Rva = attributes & 0x100 ? (int)meta_get(m, T_FieldRva, meta_find(m, T_FieldRva, 1, f->Row, &rows), 0) : 0;
        if (f->IsStatic) {
            if (f->Rva != 0) f->Address = (void*)meta_address(m, (uint32_t)f->Rva);
            else if (f->Kind == Ref || f->Kind == Struct) f->StaticIndex = layout->StaticRefs++;
            else f->Address = calloc(1, 8);
            continue;
        }
        int a = f->Align < (int)pack ? f->Align : (int)pack;
        if (a < 1) a = 1;
        if (isExplicit)
            f->Offset = layout->Start + (int)meta_get(m, T_FieldLayout, meta_find(m, T_FieldLayout, 1, f->Row, &rows), 0);
        else
            f->Offset = (end + a - 1) & -a;
        if (f->Offset + f->Size > end) end = f->Offset + f->Size;
        if (a > align) align = a;
    }
    layout->End = end;
    layout->Align = align;
    int size = (end + align - 1) & -align;
    if (size < (int)minimum) size = (int)minimum;
    layout->Size = size < 1 ? 1 : size;

    /* Which words hold references. No map if none does. */
    int words = ((layout->IsValue ? layout->Size : end) + PTR - 1) / PTR, any = 0;
    uint8_t* map = calloc(words + 1, 1);
    if (!layout->IsValue) {
        if (layout->HostBase != null) read_map(layout->HostBase, map);
        else if (layout->BaseMap != null) __builtin_memcpy(map, layout->BaseMap, layout->BaseWords);
    }
    for (FieldPlace* f = fields; f < fields + count; f++) {
        if (f->IsStatic) continue;
        if (f->Kind == Ref) map[f->Offset / PTR] = 1;
        else if (f->Map != null)
            for (int i = 0; i < (f->Size + PTR - 1) / PTR; i++)
                if (f->Map[i]) map[f->Offset / PTR + i] = 1;
    }
    for (int i = 0; i < words; i++) any |= map[i];
    if (!any) { free(map); map = null; }
    layout->Map = map;
}
