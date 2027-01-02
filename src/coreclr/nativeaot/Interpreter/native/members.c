// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "members.h"
#include "signatures.h"

const uint8_t* meta_string(const Metadata* m, uint32_t index);
uint32_t meta_find(const Metadata* m, int table, int column, uint32_t value, uint32_t* count);

enum { Static = 0x10, Virtual = 0x40, NewSlot = 0x100, Abstract = 0x400, Access = 7, Public = 6 };

/* What "!n" means in the signature of a base class: the arguments in the signature of the class that derives from it. */
typedef struct Subst { const Context* Context; const uint8_t* Args; int Count; const struct Subst* Outer; } Subst;

/* ---- Signatures ---- */

static uint32_t read_token(const uint8_t** at) {
    uint32_t value = read_number(at);
    int table = (value & 3) == 0 ? T_TypeDef : (value & 3) == 1 ? T_TypeRef : T_TypeSpec;
    return (uint32_t)table << 24 | value >> 2;
}

static void skip_type(const uint8_t** at);

static void skip_signature(const uint8_t** at) {
    if (*(*at)++ & 0x10) read_number(at);
    for (int count = read_number(at); count >= 0; count--) skip_type(at);
}

static void skip_type(const uint8_t** at) {
    switch (*(*at)++) {
        case 0x0F: case 0x10: case 0x1D: case 0x41: case 0x45: skip_type(at); break;
        case 0x11: case 0x12: case 0x13: case 0x1E: read_number(at); break;
        case 0x1F: case 0x20: read_number(at); skip_type(at); break;
        case 0x1B: skip_signature(at); break;
        case 0x14:
            skip_type(at);
            read_number(at);
            for (int lists = 0; lists < 2; lists++)
                for (int count = read_number(at); count > 0; count--) read_number(at);
            break;
        case 0x15:
            skip_type(at);
            for (int count = read_number(at); count > 0; count--) skip_type(at);
            break;
    }
}

/* Whether two definitions and references are the same type. Only those with the same name have to be looked up. */
static int same_token(const Context* a, uint32_t x, const Context* b, uint32_t y) {
    if (a->Image == b->Image && x == y) return 1;
    if (x >> 24 == T_TypeSpec || y >> 24 == T_TypeSpec) return 0;
    for (int column = 1; column <= 2; column++)
        if (__builtin_strcmp((const char*)meta_string(a->Image, meta_get(a->Image, x >> 24, x & 0xFFFFFF, column)),
                (const char*)meta_string(b->Image, meta_get(b->Image, y >> 24, y & 0xFFFFFF, column))) != 0)
            return 0;
    return sig_same(a, x, b, y);
}

static int same_signature(const Context* a, const uint8_t** p, const Subst* s, const Context* b, const uint8_t** q, const Subst* r);

/* Custom modifiers and the mark before variable arguments do not count. */
static void skip_marks(const uint8_t** at) {
    while (**at == 0x1F || **at == 0x20) { (*at)++; read_number(at); }
    if (**at == 0x41) (*at)++;
}

/* Compares two types of signatures and moves past them. After a difference the positions mean nothing. */
static int same_type(const Context* a, const uint8_t** p, const Subst* s, const Context* b, const uint8_t** q, const Subst* r) {
    skip_marks(p);
    skip_marks(q);
    if (s != NULL && **p == 0x13) {
        (*p)++;
        int index = read_number(p);
        if (index >= s->Count) return 0;
        const uint8_t* argument = s->Args;
        while (index-- > 0) skip_type(&argument);
        return same_type(s->Context, &argument, s->Outer, b, q, r);
    }
    if (r != NULL && **q == 0x13) return same_type(b, q, r, a, p, s);
    int code = *(*p)++;
    if (code != *(*q)++) return 0;
    switch (code) {
        case 0x0F: case 0x10: case 0x1D: return same_type(a, p, s, b, q, r);
        case 0x11: case 0x12: { uint32_t x = read_token(p); return same_token(a, x, b, read_token(q)); }
        case 0x13: case 0x1E: { uint32_t x = read_number(p); return x == read_number(q); }
        case 0x1B: return same_signature(a, p, s, b, q, r);
        case 0x14: {
            if (!same_type(a, p, s, b, q, r)) return 0;
            uint32_t x = read_number(p);
            if (x != read_number(q)) return 0;
            for (int lists = 0; lists < 2; lists++) {
                uint32_t count = read_number(p);
                if (count != read_number(q)) return 0;
                while (count-- > 0) { x = read_number(p); if (x != read_number(q)) return 0; }
            }
            return 1;
        }
        case 0x15: {
            if (!same_type(a, p, s, b, q, r)) return 0;
            uint32_t count = read_number(p);
            if (count != read_number(q)) return 0;
            while (count-- > 0)
                if (!same_type(a, p, s, b, q, r)) return 0;
            return 1;
        }
    }
    return 1;
}

/* A method signature: the convention, the number of type parameters, that of the parameters, then the types. */
static int same_signature(const Context* a, const uint8_t** p, const Subst* s, const Context* b, const uint8_t** q, const Subst* r) {
    int convention = *(*p)++;
    if (convention != *(*q)++) return 0;
    if (convention & 0x10) { uint32_t arity = read_number(p); if (arity != read_number(q)) return 0; }
    uint32_t count = read_number(p);
    if (count != read_number(q)) return 0;
    for (uint32_t i = 0; i <= count; i++)
        if (!same_type(a, p, s, b, q, r)) return 0;
    return 1;
}

/* ---- Lookup ---- */

static int is_named(const Target* method, const char* name) { return __builtin_strcmp(method->Name, name) == 0; }

/* A method of the type or of a base class. "s" says what the type parameters of "type" mean for the one who asks. */
static Target* find(const Members* type, const Subst* s, const char* name, const Context* m, const uint8_t* signature) {
    for (int i = 0; i < type->Count; i++) {
        const uint8_t *p = signature, *q = type->Methods[i].Signature;
        if (is_named(&type->Methods[i], name) && same_signature(m, &p, NULL, type->Context, &q, s)) return &type->Methods[i];
    }
    if (type->Base == NULL) return NULL;
    Subst base = { type->Context, type->ParentArgs, type->ParentCount, s };
    return find(type->Base, &base, name, m, signature);
}

static const uint8_t* reference_signature(const Metadata* m, uint32_t row) { return meta_blob(m, meta_get(m, T_MemberRef, row, 2), NULL); }
static const char* reference_name(const Metadata* m, uint32_t row) { return (const char*)meta_string(m, meta_get(m, T_MemberRef, row, 1)); }

Target* members_find(Members* type, const Context* context, uint32_t reference) {
    return type == NULL ? NULL : find(type, NULL, reference_name(context->Image, reference), context, reference_signature(context->Image, reference));
}

/* The first method of the type itself with a name, and with "count" parameters unless that is negative.
   "explicitToo" also takes "Namespace.Interface.Name". */
Target* members_named(const Members* type, const char* name, int count, int explicitToo) {
    int length = (int)__builtin_strlen(name);
    for (int i = 0; i < type->Count; i++) {
        Target* method = &type->Methods[i];
        int extra = (int)__builtin_strlen(method->Name) - length;
        if (extra < 0 || (extra > 0 && (!explicitToo || method->Name[extra - 1] != '.'))) continue;
        if (__builtin_strcmp(method->Name + extra, name) == 0 && (count < 0 || method->Count == count)) return method;
    }
    return NULL;
}

/* ---- Slots ---- */

/* Whether "method" of "type" has the signature of "other", which it inherits from "at" or has itself. */
static int overrides(const Members* at, const Subst* s, const Members* type, const Target* method, const Target* other) {
    if (at == other->Declaring) {
        const uint8_t *p = method->Signature, *q = other->Signature;
        return same_signature(type->Context, &p, NULL, at->Context, &q, s);
    }
    if (at->Base == NULL) return 0;
    Subst base = { at->Context, at->ParentArgs, at->ParentCount, s };
    return overrides(at->Base, &base, type, method, other);
}

/* The virtual method of a base class that a "MethodImpl" names, as for a covariant return. */
static Target* base_declaration(const Members* type, uint32_t token) {
    const Metadata* m = type->Image;
    uint32_t row = token & 0xFFFFFF;
    if (token >> 24 == T_MethodDef) {
        for (const Members* base = type->Base; base != NULL; base = base->Base)
            if (base->Image == m && (int)row >= base->FirstRow && (int)row < base->FirstRow + base->Count) return &base->Methods[row - base->FirstRow];
        return NULL;
    }
    uint32_t parent = meta_token(m, T_MemberRef, row, 0);
    if (parent >> 24 == T_TypeSpec) {
        const uint8_t* p = meta_blob(m, meta_get(m, T_TypeSpec, parent & 0xFFFFFF, 0), NULL);
        if (*p != 0x15) return NULL;
        p += 2;
        parent = read_token(&p);
    }
    /* The signature of a reference has the type parameters of the class that it names. */
    for (const Members* base = type->Base; base != NULL; base = base->Base)
        if (same_token(type->Context, parent, base->Context, (uint32_t)T_TypeDef << 24 | base->Row))
            return find(base, NULL, reference_name(m, row), type->Context, reference_signature(m, row));
    return NULL;
}

/* Gives the virtual methods of a class their slots, after those of the base class. */
static void assign_slots(Members* type) {
    const Members* base = type->Base;
    int count = base == NULL ? 0 : base->VtableCount;
    type->Vtable = malloc((count + type->Count + 1) * sizeof(Target*));
    if (count != 0) __builtin_memcpy(type->Vtable, base->Vtable, count * sizeof(Target*));
    for (int i = 0; i < type->Count; i++) {
        Target* method = &type->Methods[i];
        if (!(method->Flags & MethodVirtual) || (method->Flags & MethodStatic)) continue;
        int slot = -1;
        if (!(method->Attributes & NewSlot))
            for (int j = count - 1; j >= 0 && slot < 0; j--)
                if (is_named(type->Vtable[j], method->Name) && overrides(type, NULL, type, method, type->Vtable[j])) slot = j;
        if (slot < 0) {
            method->IsOverride = !(method->Attributes & NewSlot);
            slot = count++;
        } else
            method->IsOverride = type->Vtable[slot]->IsOverride;
        type->Vtable[slot] = method;
        method->Slot = slot;
    }
    type->VtableCount = count;

    uint32_t rows, row = meta_find(type->Image, T_MethodImpl, 0, type->Row, &rows);
    int aliases = base == NULL ? 0 : base->AliasCount;
    type->Aliases = malloc((aliases + rows + 1) * sizeof(Alias));
    if (aliases != 0) __builtin_memcpy(type->Aliases, base->Aliases, aliases * sizeof(Alias));
    for (; rows != 0; rows--, row++) {
        uint32_t body = meta_token(type->Image, T_MethodImpl, row, 1);
        int index = (int)(body & 0xFFFFFF) - type->FirstRow;
        if (body >> 24 != T_MethodDef || index < 0 || index >= type->Count) continue;
        const Target* method = &type->Methods[index];
        if (method->Slot < 0 || !(method->Attributes & NewSlot)) continue;
        Target* declared = base_declaration(type, meta_token(type->Image, T_MethodImpl, row, 2));
        if (declared != NULL && declared->Slot >= 0) type->Aliases[aliases++] = (Alias){ declared->Slot, method->Slot };
    }
    type->AliasCount = aliases;
    for (int i = 0; i < aliases; i++) type->Vtable[type->Aliases[i].From] = type->Vtable[type->Aliases[i].To];
}

Members* members_load(const Context* context, uint32_t type, Members* base, int isInterface) {
    const Metadata* m = context->Image;
    Members* members = calloc(1, sizeof(Members));
    members->Context = context;
    members->Image = m;
    members->Base = base;
    members->Row = type;
    members->FirstRow = meta_get(m, T_TypeDef, type, 5);
    int end = type == m->Rows[T_TypeDef] ? (int)m->Rows[T_MethodDef] + 1 : (int)meta_get(m, T_TypeDef, type + 1, 5);
    members->Count = end - members->FirstRow;
    members->Methods = calloc(members->Count + 1, sizeof(Target));

    uint32_t parent = meta_token(m, T_TypeDef, type, 3);
    if (parent >> 24 == T_TypeSpec) {
        const uint8_t* p = meta_blob(m, meta_get(m, T_TypeSpec, parent & 0xFFFFFF, 0), NULL);
        if (*p == 0x15) {
            p += 2;
            read_token(&p);
            members->ParentCount = read_number(&p);
            members->ParentArgs = p;
        }
    }

    for (int i = 0; i < members->Count; i++) {
        Target* method = &members->Methods[i];
        uint32_t row = members->FirstRow + i;
        int implementation = meta_get(m, T_MethodDef, row, 1), attributes = meta_get(m, T_MethodDef, row, 2);
        method->What = IsInterpretedMethod;
        method->Row = row;
        method->Rva = meta_get(m, T_MethodDef, row, 0);
        method->Attributes = attributes;
        method->Slot = -1;
        method->Declaring = members;
        method->Name = (const char*)meta_string(m, meta_get(m, T_MethodDef, row, 3));
        method->Signature = meta_blob(m, meta_get(m, T_MethodDef, row, 4), NULL);
        const uint8_t* p = method->Signature;
        if (*p++ & 0x10) method->Arity = read_number(&p);
        method->Count = read_number(&p);
        /* 0x68: NoInlining, Synchronized and NoOptimization. */
        method->Flags = (attributes & Static ? MethodStatic : 0) | (attributes & Virtual ? MethodVirtual : 0) |
            (is_named(method, ".cctor") ? MethodCctor : 0) | ((attributes & Abstract) || (implementation & 0x68) ? MethodNoInline : 0);
    }
    if (!isInterface) assign_slots(members);
    return members;
}

/* Fills the types of the signature. Returns 0 if one of them cannot be loaded: "sig_error" has why. */
int members_describe(Target* method) {
    if (method->Parameters != NULL || method->Declaring == NULL) return 1;
    Type** types = sig_method(method->Declaring->Context, method->Signature);
    if (types == NULL) return 0;
    method->Owner = method->Declaring->Type;
    method->Return = types[0];
    __atomic_store_n(&method->Parameters, types + 1, __ATOMIC_RELEASE);
    return 1;
}

/* ---- Overrides and implementations ---- */

Target* members_override(const Members* type, const Target* declared) {
    return type == NULL || declared->Slot < 0 || declared->Slot >= type->VtableCount ? NULL : type->Vtable[declared->Slot];
}

static int same_parameters(const Target* a, const Target* b) {
    if (a->Count != b->Count) return 0;
    for (int i = 0; i < a->Count; i++)
        if (a->Parameters[i] != b->Parameters[i]) return 0;
    return 1;
}

/* The override of a virtual method of a class of the app. */
Target* members_override_host(const Members* type, const Target* declared, const MemberCallbacks* callbacks) {
    if (type == NULL) return NULL;
    for (int i = 0; i < type->VtableCount; i++) {
        Target* method = type->Vtable[i];
        if (!method->IsOverride || !is_named(method, declared->Name)) continue;
        members_describe(method);
        if (method->Parameters != NULL && same_parameters(method, declared)) return method;
    }
    return NULL;
}

/* What an interface method runs for a class, or null if that has nothing for it. */
Target* members_implementation(Members* type, Target* declared, const MemberCallbacks* callbacks) {
    for (const Members* at = type; at != NULL; at = at->Base) {
        Target* body = NULL;
        /* "void IFoo.Bar()" is private and says what it implements. */
        uint32_t rows, row = meta_find(at->Image, T_MethodImpl, 0, at->Row, &rows);
        for (; rows != 0 && body == NULL; rows--, row++) {
            if (callbacks->Declaration(at, meta_token(at->Image, T_MethodImpl, row, 2)) != declared) continue;
            int index = (int)(meta_token(at->Image, T_MethodImpl, row, 1) & 0xFFFFFF) - at->FirstRow;
            if (index >= 0 && index < at->Count) body = &at->Methods[index];
        }
        for (int i = 0; i < at->Count && body == NULL; i++) {
            Target* method = &at->Methods[i];
            if (!(method->Flags & MethodVirtual) || (method->Flags & MethodStatic) || (method->Attributes & Access) != Public ||
                method->Count != declared->Count || !is_named(method, declared->Name))
                continue;
            members_describe(method);
            members_describe(declared);
            if (method->Parameters != NULL && declared->Parameters != NULL && method->Return == declared->Return && same_parameters(method, declared))
                body = method;
        }
        if (body != NULL) return body->Slot >= 0 && body->Slot < type->VtableCount ? type->Vtable[body->Slot] : body;
    }
    return NULL;
}

/* Whether a method of the type itself can be the override of a method of the app, and has none yet. */
static int is_open_override(const Target* method) {
    return method->IsOverride && method->Overrides == NULL && !is_named(method, "Finalize");
}

int members_can_override(const Members* type, const char* name) {
    for (int i = 0; i < type->Count; i++)
        if (is_open_override(&type->Methods[i]) && is_named(&type->Methods[i], name)) return 1;
    return 0;
}

/* Matches the virtual methods of one base class of the app. Those of the nearest class come first. */
void members_override_level(Members* type, Target* const* declared, int count, const MemberCallbacks* callbacks) {
    for (int i = 0; i < type->Count; i++) {
        Target* method = &type->Methods[i];
        if (!is_open_override(method)) continue;
        for (int j = 0; j < count; j++) {
            if (!is_named(method, declared[j]->Name)) continue;
            members_describe(method);
            if (method->Parameters != NULL && same_parameters(method, declared[j])) method->Overrides = declared[j];
        }
    }
}
