// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* Translates IL to the bytecode of "loop.c". The evaluation stack becomes frame slots, so an instruction like "a + b"
   on locals is one instruction without pushes and pops.

   C# answers the questions about types and members, and its answers are kept for each token. It can fail to find
   something. Then "error" is set, nothing more is emitted for the instruction, and the instruction becomes one that
   throws: the code can still run if it does not get there. */
#include "translate.h"
#include "fuse.g.h"

#define null NULL
typedef uint8_t byte;
#define PTR ((int)sizeof(void*))
#define IS32 (sizeof(void*) == 4)

typedef struct Entry {
    Type* Type;             /* Can be null for numbers. */
    void* Token;            /* What "ldftn" or "ldtoken" pushed. */
    int64_t Bits;           /* A constant of 64 bits. */
    int Offset;             /* Its own slot. */
    int Alias;              /* The local that it is a copy of, or -1. The copy is made when it is needed. */
    int Const;
    int AddressOf;          /* The address of this frame offset, or -1. */
    byte Kind;              /* I4, I8, I, R4, R8, Ref, ByRef or Struct. */
    byte IsConst, IsWide, TokenVirtual;
} Entry;
typedef struct Label { int Count; Entry Entries[]; } Label;
typedef struct Cached { uint32_t Key; void* Value; } Cached;
typedef struct Fixup { int At, IL; } Fixup;
typedef struct Block { struct Block* Next; size_t Used, Size; } Block;

/* What belongs to the method whose IL is being read: an inlined one or the method itself. */
typedef struct Reading {
    Target* Method; Context* Context;
    Type **Args, **Locals; int *ArgOffsets, *LocalOffsets; byte *ArgAddressed, *LocalAddressed, *IsTarget;
    int ArgCount, LocalCount, ClauseCount, Offset, InlineArgs, Next;
    const byte* Il; int Length;
} Reading;

typedef struct Translator {
    Reading r;
    Target* method;
    int *code; int codeCount, codeSize;
    int *data; int dataCount, dataSize;
    Entry* stack; int count, stackSize;
    Fixup* fixups; int fixupCount, fixupSize;
    Label** labels; int* codeAt;
    Clause* clauses;
    int stackBase, frameSize, regionSlot;
    int lastResult;         /* Where the last instruction has its result operand. */
    int lastStart;          /* The last instruction, if the next one can become one with it. */
    int addStart;           /* The last addition, which can become one with the branch at the end of a loop. */
    int isLeaf, isFieldNext, inlineDepth;
    Type* constrained;
    const byte* ip;
    Block* blocks;
} Translator;

static Callbacks cb;
static Type* known[KnownCount];
static int error, optimize;     /* "error" is the handle of the exception. Only one thread translates at a time. */

static void* arena(Translator* t, size_t size) {
    size = (size + 7) & ~(size_t)7;
    if (t->blocks == null || t->blocks->Used + size > t->blocks->Size) {
        size_t space = size > 16000 ? size : 16000;
        Block* block = malloc(sizeof(Block) + 8 + space);
        block->Next = t->blocks; block->Used = 0; block->Size = space;
        t->blocks = block;
    }
    byte* p = (byte*)t->blocks + ((sizeof(Block) + 7) & ~(size_t)7) + t->blocks->Used;
    t->blocks->Used += size;
    return __builtin_memset(p, 0, size);
}
#define GROW(array, count, size) if ((count) > (size)) { size = (count) * 2 + 16; array = realloc(array, (size_t)(size) * sizeof(*array)); }
static inline int max(int a, int b) { return a > b ? a : b; }
static inline int align8(int value) { return (value + 7) & ~7; }
static inline int is_small(int kind) { return kind >= I1 && kind <= U2; }
static inline int is32(int kind) { return kind == I4 || kind == R4 || (IS32 && (kind == I || kind == ByRef || kind == Ref)); }
static inline int is_float(int kind) { return kind == R4 || kind == R8; }
static inline int stack_kind(int kind) { return kind >= I1 && kind <= U4 && kind != Void ? I4 : kind == U8 ? I8 : kind == U ? I : kind; }
static inline int is_value(const Type* type) { return type->Flags & TypeValue; }
static void fail(int what, void* of, int value) { if (!error) error = cb.Make(what, of, value); }

static int size_of(Type* type) {
    switch (type->Kind) {
        case I1: case U1: return 1;
        case I2: case U2: return 2;
        case I4: case U4: case R4: return 4;
        case I8: case U8: case R8: return 8;
        case Void: return 0;
        case Struct:
            if (type->Size < 0) cb.Load(type);
            return type->Size < 0 ? 8 : type->Size;
        default: return PTR;
    }
}
static void* table_of(Type* type) { return type->Table != null ? type->Table : (type->Table = cb.Table(type)); }
static Type* by_ref(Type* type) { return type->ByRefOf != null ? type->ByRefOf : (type->ByRefOf = cb.Derive(type, 0)); }
static Type* array_of(Type* type) { return type->ArrayOf != null ? type->ArrayOf : (type->ArrayOf = cb.Derive(type, 1)); }

/* ---- Tokens and signatures ---- */

static void* resolve(Context* context, int use, uint32_t token) {
    /* No token means two different things for these, except one of "ldtoken". */
    uint32_t key = use == UseToken ? token | 0x80000000 : token;
    if (context->CacheSize != 0)
        for (uint32_t i = key * 0x9E3779B1u;; i++) {
            Cached* c = &context->Cache[i & (context->CacheSize - 1)];
            if (c->Key == key) return c->Value;
            if (c->Key == 0) break;
        }
    void* value = cb.Resolve(context, use, token);
    if (value == null) return null;
    if (context->CacheCount * 2 >= context->CacheSize) {
        int size = context->CacheSize == 0 ? 32 : context->CacheSize * 2;
        Cached* table = calloc(size, sizeof(Cached));
        for (int j = 0; j < context->CacheSize; j++) {
            Cached old = context->Cache[j];
            if (old.Key == 0) continue;
            uint32_t i = old.Key * 0x9E3779B1u;
            while (table[i & (size - 1)].Key != 0) i++;
            table[i & (size - 1)] = old;
        }
        free(context->Cache);
        context->Cache = table; context->CacheSize = size;
    }
    uint32_t i = key * 0x9E3779B1u;
    while (context->Cache[i & (context->CacheSize - 1)].Key != 0) i++;
    context->Cache[i & (context->CacheSize - 1)] = (Cached){ key, value };
    context->CacheCount++;
    return value;
}

/* These stand for what could not be found until the instruction ends. */
static Type* resolve_type(Context* context, uint32_t token) { Type* type = resolve(context, UseType, token); return type != null ? type : known[KnownObject]; }

static Type* read_signature_type(Translator* t, Context* context, const byte** p) {
    static const byte s_primitives[] = { KnownVoid, KnownVoid, KnownBoolean, KnownChar, KnownSByte, KnownByte, KnownInt16, KnownUInt16, KnownInt32, KnownUInt32,
        KnownInt64, KnownUInt64, KnownSingle, KnownDouble, KnownString };
    Type* result;
    while (1) {
        int element = *(*p)++;
        switch (element) {
            case 0x1F: case 0x20: read_number(p); continue;     /* Modifiers. */
            case 0x45: continue;                                /* Pinned. */
            case 0x0F: result = cb.Derive(read_signature_type(t, context, p), -100); break;
            case 0x10: result = by_ref(read_signature_type(t, context, p)); break;
            case 0x1D: result = array_of(read_signature_type(t, context, p)); break;
            case 0x11: case 0x12: {
                uint32_t value = read_number(p);
                static const byte s_tables[] = { T_TypeDef, T_TypeRef, T_TypeSpec, 0 };
                return resolve_type(context, (uint32_t)s_tables[value & 3] << 24 | value >> 2);
            }
            case 0x13: { int i = (int)read_number(p); if (i < context->TypeArgCount) return context->TypeArgs[i]; result = cb.Parameter(1000 + i); break; }
            case 0x1E: { int i = (int)read_number(p); if (i < context->MethodArgCount) return context->MethodArgs[i]; result = cb.Parameter(i); break; }
            case 0x14: {
                Type* of = read_signature_type(t, context, p);
                int rank = (int)read_number(p);
                for (int i = 0; i < 2; i++) for (int n = (int)read_number(p); n > 0; n--) read_number(p);
                result = cb.Derive(of, -rank);
                break;
            }
            case 0x15: {
                Type* of = read_signature_type(t, context, p);
                int count = (int)read_number(p);
                Type** args = arena(t, count * sizeof(Type*));
                for (int i = 0; i < count; i++) args[i] = read_signature_type(t, context, p);
                result = error ? null : cb.Instantiate(of, args, count);
                break;
            }
            case 0x1B: {
                int header = *(*p)++;
                if (header & 0x10) read_number(p);
                for (int n = (int)read_number(p) + 1; n > 0; n--) read_signature_type(t, context, p);
                result = cb.Derive(known[KnownVoid], -100);
                break;
            }
            case 0x18: return known[KnownIntPtr];
            case 0x19: return known[KnownUIntPtr];
            case 0x1C: return known[KnownObject];
            default:
                if (element < (int)sizeof(s_primitives)) return known[s_primitives[element]];
                fail(MakeInvalid, null, 0);
                return known[KnownObject];
        }
        return result != null ? result : known[KnownObject];
    }
}

static const byte* signature_of(const Metadata* m, uint32_t token) {
    uint32_t length;
    return meta_blob(m, meta_get(m, T_StandAloneSig, token & 0xFFFFFF, 0), &length);
}
static int read_locals(Translator* t, Context* context, const Body* body, Type*** locals) {
    *locals = null;
    if (body->LocalsToken == 0) return 0;
    const byte* p = signature_of(context->Image, body->LocalsToken) + 1;
    int count = (int)read_number(&p);
    *locals = arena(t, count * sizeof(Type*));
    for (int i = 0; i < count; i++) (*locals)[i] = read_signature_type(t, context, &p);
    return count;
}

/* ---- Reading IL ---- */

static int read_op(const byte** p) { int value = *(*p)++; return value == 0xFE ? 0xFE00 | *(*p)++ : value; }
/* Of a branch, or 0. */
static int branch_size(int op) { return op >= 0x2B && op <= 0x37 || op == 0xDE ? 1 : op >= 0x38 && op <= 0x44 || op == 0xDD ? 4 : 0; }
static int operand_size(int op) {
    switch (op) {
        case 0x21: case 0x23: return 8;
        case 0x0E: case 0x0F: case 0x10: case 0x11: case 0x12: case 0x13: case 0x1F: case 0xFE12: return 1;
        case 0xFE09: case 0xFE0A: case 0xFE0B: case 0xFE0C: case 0xFE0D: case 0xFE0E: return 2;
        case 0x20: case 0x22: case 0x27: case 0x28: case 0x29: case 0x6F: case 0x70: case 0x71: case 0x72: case 0x73: case 0x74: case 0x75: case 0x79:
        case 0x7B: case 0x7C: case 0x7D: case 0x7E: case 0x7F: case 0x80: case 0x81: case 0x8C: case 0x8D: case 0x8F: case 0xA3: case 0xA4: case 0xA5:
        case 0xC2: case 0xC6: case 0xD0: case 0xFE06: case 0xFE07: case 0xFE15: case 0xFE16: case 0xFE1C: return 4;
    }
    return 0;
}
static void skip(const byte** p) {
    int op = read_op(p);
    if (op == 0x45) { int count = (int)read4(*p); *p += 4 + 4 * (ptrdiff_t)count; }
    else *p += branch_size(op) + operand_size(op);
}

/* Finds the branch targets, and the locals whose address is taken. */
static void find_targets(Translator* t) {
    Reading* r = &t->r;
    r->IsTarget = arena(t, r->Length + 2);
    r->ArgAddressed = arena(t, r->ArgCount + 1);
    r->LocalAddressed = arena(t, r->LocalCount + 1);
    const byte *p = r->Il, *end = p + r->Length;
#define TARGET(at) { uint32_t to = (uint32_t)(at); if (to > (uint32_t)r->Length) { fail(MakeInvalid, null, 0); return; } r->IsTarget[to] = 1; }
#define ADDRESSED(flags, count, index) { int i = (int)(index); if (i < (count)) (flags)[i] = 1; }
    while (p < end) {
        int op = read_op(&p);
        switch (op) {
            case 0x12: ADDRESSED(r->LocalAddressed, r->LocalCount, *p++) break;
            case 0xFE0D: ADDRESSED(r->LocalAddressed, r->LocalCount, read2(p)) p += 2; break;
            case 0x0F: ADDRESSED(r->ArgAddressed, r->ArgCount, *p++) break;
            case 0xFE0A: ADDRESSED(r->ArgAddressed, r->ArgCount, read2(p)) p += 2; break;
            case 0x45: {
                int count = (int)read4(p);
                p += 4;
                int from = (int)(p - r->Il) + 4 * count;
                while (count-- > 0) { TARGET(from + (int)read4(p)) p += 4; }
                break;
            }
            default: {
                int size = branch_size(op);
                if (size != 0) { int delta = size == 1 ? (int8_t)*p : (int)read4(p); p += size; TARGET(p - r->Il + delta) }
                else p += operand_size(op);
            }
        }
    }
    for (int i = 0; i < r->ClauseCount; i++) {
        Clause* c = &t->clauses[i];
        TARGET(c->HandlerStart) TARGET(c->TryStart)
        if (c->Kind == 1) TARGET(c->FilterStart)
    }
}

/* ---- The evaluation stack and emitting ---- */

static inline int size_of_entry(const Entry* e) { return e->Kind == Struct ? size_of(e->Type) : 8; }
static int top(Translator* t) { return t->count == 0 ? t->stackBase : t->stack[t->count - 1].Offset + align8(size_of_entry(&t->stack[t->count - 1])); }
static void add_entry(Translator* t, Entry e) { GROW(t->stack, t->count + 1, t->stackSize) t->stack[t->count++] = e; }
static int push(Translator* t, int kind, Type* type) {
    int offset = top(t);
    add_entry(t, (Entry){ .Kind = (byte)stack_kind(kind), .Type = type, .Offset = offset, .Alias = -1, .AddressOf = -1 });
    t->frameSize = max(t->frameSize, top(t));
    return offset;
}
static int push_type(Translator* t, Type* type) { return push(t, type->Kind, type); }
static Entry pop(Translator* t) {
    if (t->count == 0 || (t->r.InlineArgs >= 0 && t->count <= t->r.InlineArgs)) { fail(MakeInvalid, null, 0); return (Entry){ .Kind = I4, .Offset = t->stackBase, .Alias = -1, .AddressOf = -1 }; }
    return t->stack[--t->count];
}
/* The one that is "depth" below the top. */
static Entry* peek(Translator* t, int depth) {
    static Entry none;
    if (depth < 0 || depth >= t->count) { fail(MakeInvalid, null, 0); none = (Entry){ .Kind = I4, .Offset = t->stackBase, .Alias = -1, .AddressOf = -1 }; return &none; }
    return &t->stack[t->count - 1 - depth];
}

static int try_fuse(Translator* t, int op, const int* operands, int count) {
    int first = t->code[t->lastStart];
    if (s_lengths[first] == 0) return 0;
    int value = t->code[t->lastStart + 1];
    if (value < t->stackBase) return 0;
    for (int i = 0; i < count && i < 3; i++) {
        if (operands[i] != value) continue;
        int both = fuse(first, op, i + 1);
        if (both == OP_Invalid) continue;
        int result = has_result(op), isOverwritten = result && operands[0] == value;
        for (int j = result; j < count; j++) if (j != i && operands[j] == value) return 0;
        for (int j = 0; j < t->count; j++) {
            const Entry* e = &t->stack[j];
            if (e->Alias == value || (e->Offset == value && e->Alias < 0 && !e->IsConst && !e->IsWide && e->AddressOf < 0 && !isOverwritten)) return 0;
        }
        GROW(t->code, t->codeCount + count, t->codeSize)
        int* code = t->code + t->lastStart;
        *code = both;
        for (int j = 1; t->lastStart + j + 1 < t->codeCount; j++) code[j] = code[j + 1];
        t->codeCount--;
        t->lastResult = t->codeCount;
        for (int j = 0; j < count; j++) if (j != i) t->code[t->codeCount++] = operands[j];
        t->lastStart = -1;
        return 1;
    }
    return 0;
}

static void emit(Translator* t, int op, const int* operands, int count) {
    if (error) return;
    if (op == OP_Call || op == OP_CallVirt || op == OP_CallHostVirt || op == OP_CallHostConstrained || op == OP_CallDelegate) t->isLeaf = 0;
    if (t->lastStart >= 0 && try_fuse(t, op, operands, count)) return;
    t->lastStart = t->codeCount;
    if (op == OP_AddI4 || op == OP_AddI4Imm) t->addStart = t->lastStart;
    GROW(t->code, t->codeCount + count + 1, t->codeSize)
    t->code[t->codeCount++] = op;
    t->lastResult = t->codeCount;
    for (int i = 0; i < count; i++) t->code[t->codeCount++] = operands[i];
}
#define EMIT(op, ...) { const int operands_[] = { __VA_ARGS__ }; emit(t, op, operands_, sizeof(operands_) / sizeof(int)); }
#define EMIT0(op) emit(t, op, null, 0);
static void emit_word(Translator* t, int word) { if (error) return; GROW(t->code, t->codeCount + 1, t->codeSize) t->code[t->codeCount++] = word; }
static void emit_target(Translator* t, int target) {
    if (error) return;
    GROW(t->fixups, t->fixupCount + 1, t->fixupSize)
    t->fixups[t->fixupCount++] = (Fixup){ t->codeCount, target };
    emit_word(t, 0);
    t->lastStart = -1;
}
#define LOW(p) ((int)(intptr_t)(p))
#define HIGH(p) ((int)((int64_t)(intptr_t)(p) >> 32))

static int data(Translator* t, int handle) {
    for (int i = 0; i < t->dataCount; i++) if (t->data[i] == handle) return i;
    if (error && handle != error) return 0;
    GROW(t->data, t->dataCount + 1, t->dataSize)
    t->data[t->dataCount] = handle;
    return t->dataCount++;
}

static void emit_move(Translator* t, int kind, Type* type, int to, int from) {
    if (kind == Struct) EMIT(OP_MovN, to, from, size_of(type))
    else EMIT(is32(kind) ? OP_Mov4 : OP_Mov8, to, from)
}
static void emit_long(Translator* t, int to, int64_t value) { EMIT(OP_Ldc8, to, (int)value, (int)(value >> 32)) }
static void emit_address(Translator* t, int to, void* value) { emit_long(t, to, IS32 ? (int64_t)(uint32_t)(uintptr_t)value : (int64_t)(intptr_t)value); }

/* Gets a frame offset that has the value, which can be that of a local. */
static int use(Translator* t, const Entry* e) {
    if (e->Alias >= 0) return e->Alias;
    if (e->IsWide) emit_long(t, e->Offset, e->Bits);
    else if (e->IsConst && !is32(e->Kind)) emit_long(t, e->Offset, e->Const);
    else if (e->IsConst) EMIT(OP_Ldc4, e->Offset, e->Const)
    else if (e->AddressOf >= 0) EMIT(OP_LdFrameA, e->Offset, e->AddressOf)
    return e->Offset;
}
static int use_pop(Translator* t) { Entry e = pop(t); return use(t, &e); }

/* Puts a stack entry in its own slot. */
static void materialize(Translator* t, int index) {
    Entry e = t->stack[index];
    int from = use(t, &e);
    if (from != e.Offset) emit_move(t, e.Kind, e.Type, e.Offset, from);
    e.Alias = e.AddressOf = -1;
    e.IsConst = e.IsWide = 0;
    t->stack[index] = e;
    t->lastResult = -1;
}
static void flush(Translator* t) { for (int i = 0; i < t->count; i++) materialize(t, i); }
static int materialized(Translator* t, Entry e) { add_entry(t, e); materialize(t, t->count - 1); t->count--; return e.Offset; }

static void push_copy(Translator* t, Entry e) {
    /* What is above a value never outlives it, so the copy can wait. */
    if (e.Alias < 0 && !e.IsConst && !e.IsWide && e.AddressOf < 0) e.Alias = e.Offset;
    e.Offset = top(t);
    add_entry(t, e);
    t->frameSize = max(t->frameSize, top(t));
}
static void push_wide(Translator* t, int kind, int64_t bits) { push(t, kind, null); Entry* e = peek(t, 0); e->IsWide = 1; e->Bits = bits; }
static void push_const(Translator* t, int value) { push(t, I4, null); Entry* e = peek(t, 0); e->IsConst = 1; e->Const = value; }
static void push_address_of(Translator* t, int offset) { push(t, ByRef, null); peek(t, 0)->AddressOf = offset; }

/* ---- Blocks ---- */

static void save_label(Translator* t, int target) {
    if (error || t->labels[target] != null) return;
    Label* label = arena(t, sizeof(Label) + t->count * sizeof(Entry));
    label->Count = t->count;
    __builtin_memcpy(label->Entries, t->stack, t->count * sizeof(Entry));
    t->labels[target] = label;
}

static int start_instruction(Translator* t, int reachable) {
    int offset = t->r.Offset;
    if (!t->r.IsTarget[offset]) return reachable;
    if (reachable) { flush(t); save_label(t, offset); }
    t->lastResult = t->lastStart = -1;
    int isHandler = 0;
    for (int i = 0; i < t->r.ClauseCount; i++) {
        Clause* c = &t->clauses[i];
        if (c->HandlerStart != offset && !(c->Kind == 1 && c->FilterStart == offset)) continue;
        isHandler = 1;
        t->count = 0;
        if (c->Kind <= 1) push(t, Ref, c->CatchType != null ? c->CatchType : known[KnownException]);
    }
    if (!isHandler && !reachable) {
        t->count = 0;
        Label* label = t->labels[offset];
        if (label != null) for (int i = 0; i < label->Count; i++) add_entry(t, label->Entries[i]);
    }
    t->codeAt[offset] = t->codeCount;
    return 1;
}

/* The index of the innermost clause whose try block has the offset, plus one. */
static int region_of(Translator* t, int offset) {
    for (int i = 0; i < t->r.ClauseCount; i++) if (offset >= t->clauses[i].TryStart && offset < t->clauses[i].TryEnd) return i + 1;
    return 0;
}
static int is_region_start(Translator* t, int offset) {
    for (int i = 0; i < t->r.ClauseCount; i++) {
        Clause* c = &t->clauses[i];
        if (c->TryStart == offset || c->HandlerStart == offset || (c->Kind == 1 && c->FilterStart == offset) || c->TryEnd == offset) return 1;
    }
    return 0;
}
static void emit_region(Translator* t, int offset) { EMIT(OP_SetRegion, t->regionSlot, region_of(t, offset)) }

/* The slot of the innermost clause whose handler has the offset. */
static int handler_slot(Translator* t, int offset) {
    int best = -1;
    for (int i = 0; i < t->r.ClauseCount; i++) {
        Clause* c = &t->clauses[i];
        if (offset >= c->HandlerStart && offset < c->HandlerEnd &&
            (best < 0 || c->HandlerEnd - c->HandlerStart < t->clauses[best].HandlerEnd - t->clauses[best].HandlerStart)) best = i;
    }
    if (best < 0) { fail(MakeInvalid, null, 0); return 0; }
    return t->clauses[best].Slot;
}

/* ---- Loads and stores ---- */

/* Something else can have written a small integer through its address, so only its own bytes count. */
static void load_frame_value(Translator* t, Type* type, int to, int from) {
    if (is_small(type->Kind)) EMIT(OP_LdFrameI1 + (type->Kind - I1), to, from)
    else emit_move(t, stack_kind(type->Kind), type, to, from);
}
static void load_frame(Translator* t, Type* type, int from, int isAddressed) {
    int to = push_type(t, type);
    /* The copy is only made if something writes to the local while this is on the stack. */
    if (!isAddressed || (type->Kind == Struct && t->isFieldNext)) { peek(t, 0)->Alias = from; return; }
    load_frame_value(t, type, to, from);
}
static void load_frame_field(Translator* t, int from, Type* type) { int to = push_type(t, type); load_frame_value(t, type, to, from); }
#define CHECK_INDEX(index, count) if ((index) >= (count)) { fail(MakeInvalid, null, 0); return; }
static void load_arg(Translator* t, int index) {
    CHECK_INDEX(index, t->r.ArgCount)
    if (t->r.InlineArgs >= 0 && !t->r.ArgAddressed[index]) push_copy(t, t->stack[t->r.InlineArgs + index]);
    else load_frame(t, t->r.Args[index], t->r.ArgOffsets[index], t->r.ArgAddressed[index]);
}
static void load_local(Translator* t, int index) { CHECK_INDEX(index, t->r.LocalCount) load_frame(t, t->r.Locals[index], t->r.LocalOffsets[index], t->r.LocalAddressed[index]); }

static int fits(int value, int kind) { return value == (kind == I1 ? (int8_t)value : kind == U1 ? (uint8_t)value : kind == I2 ? (int16_t)value : (uint16_t)value); }
static void emit_narrow(Translator* t, int kind, int to, int from) { EMIT(kind == I1 ? OP_ConvI4I1 : kind == U1 ? OP_ConvI4U1 : kind == I2 ? OP_ConvI4I2 : OP_ConvI4U2, to, from) }

static int to_float(Translator* t, const Entry* e, int kind) {
    int from = use(t, e);
    if (e->Kind == kind) return from;
    EMIT(kind == R4 ? OP_ConvR8R4 : OP_ConvR4R8, e->Offset, from)
    return e->Offset;
}

/* Converts a value where IL does so implicitly, and gets a slot that has it. */
static int use_as(Translator* t, const Entry* e, Type* type) {
    int kind = type->Kind;
    if (is_float(kind)) return to_float(t, e, kind);
    if ((kind == I || kind == U) && e->Kind == I4 && !IS32) { int from = use(t, e); EMIT(OP_ConvI4I8, e->Offset, from) return e->Offset; }
    if (is_small(kind) && e->Type != type && !(e->IsConst && fits(e->Const, kind))) { int from = use(t, e); emit_narrow(t, kind, e->Offset, from); return e->Offset; }
    return use(t, e);
}

static void store_frame(Translator* t, Type* type, int to) {
    /* Copies of the old value that are still on the stack have to be made now. */
    Entry value = pop(t);
    for (int i = 0; i < t->count; i++) if (t->stack[i].Alias == to) materialize(t, i);
    if (value.IsConst && type->Kind != Struct && is32(stack_kind(type->Kind)) && (!is_small(type->Kind) || fits(value.Const, type->Kind))) {
        EMIT(OP_Ldc4, to, value.Const)
        t->lastResult = -1;
        return;
    }
    if (value.IsWide && stack_kind(type->Kind) == value.Kind) { emit_long(t, to, value.Bits); t->lastResult = -1; return; }
    int last = t->lastResult, count = t->codeCount;
    int from = use_as(t, &value, type);
    if (count != t->codeCount) last = t->lastResult;
    if (from == to) return;
    if (from == value.Offset && last >= 0 && last < t->codeCount && t->code[last] == from && type->Kind != Struct) { if (!error) t->code[last] = to; }
    else emit_move(t, stack_kind(type->Kind), type, to, from);
    t->lastResult = -1;
}
static void store_arg(Translator* t, int index) { CHECK_INDEX(index, t->r.ArgCount) store_frame(t, t->r.Args[index], t->r.ArgOffsets[index]); }
static void store_local(Translator* t, int index) { CHECK_INDEX(index, t->r.LocalCount) store_frame(t, t->r.Locals[index], t->r.LocalOffsets[index]); }

static Type* kind_type(int kind) {
    switch (kind) {
        case I1: return known[KnownSByte]; case U1: return known[KnownByte]; case I2: return known[KnownInt16]; case U2: return known[KnownUInt16];
        case I4: return known[KnownInt32]; case I8: return known[KnownInt64]; case I: return known[KnownIntPtr];
        case R4: return known[KnownSingle]; case R8: return known[KnownDouble];
    }
    return known[KnownObject];
}

static void load_field(Translator* t, Entry from, Type* type, int offset) {
    if (from.AddressOf >= 0) { load_frame_field(t, from.AddressOf + offset, type); return; }
    int address = use(t, &from), to = push_type(t, type);
    switch (type->Kind) {
        case I1: EMIT(OP_LdFldI1, to, address, offset) break;
        case U1: EMIT(OP_LdFldU1, to, address, offset) break;
        case I2: EMIT(OP_LdFldI2, to, address, offset) break;
        case U2: EMIT(OP_LdFldU2, to, address, offset) break;
        case Struct: EMIT(OP_LdFldN, to, address, offset, size_of(type)) break;
        default: EMIT(is32(stack_kind(type->Kind)) ? OP_LdFld4 : OP_LdFld8, to, address, offset)
    }
}
static void store_field(Translator* t, Entry to, Entry value, Type* type, int offset) {
    /* The address comes first on the stack, so using it can't touch the slot of the value. */
    int address = to.AddressOf >= 0 ? 0 : use(t, &to);
    int from = use_as(t, &value, type);
    t->lastResult = -1;
    int kind = type->Kind;
    if (to.AddressOf >= 0) {
        int target = to.AddressOf + offset;
        if (kind == I1 || kind == U1) EMIT(OP_StFrame1, target, from)
        else if (kind == I2 || kind == U2) EMIT(OP_StFrame2, target, from)
        else emit_move(t, stack_kind(kind), type, target, from);
    }
    else if (kind == I1 || kind == U1) EMIT(OP_StFld1, address, offset, from)
    else if (kind == I2 || kind == U2) EMIT(OP_StFld2, address, offset, from)
    else if (kind == Ref) EMIT(OP_StFldRef, address, offset, from)
    else if (kind == Struct) EMIT(OP_StFldN, address, offset, from, size_of(type))
    else EMIT(is32(stack_kind(kind)) ? OP_StFld4 : OP_StFld8, address, offset, from)
    t->lastResult = -1;
}
static void store_indirect(Translator* t, int kind) { Entry value = pop(t), to = pop(t); store_field(t, to, value, kind_type(kind), 0); }

static void load_element(Translator* t, int kind, Type* type) {
    Entry index = pop(t), array = pop(t);
    int a = use(t, &array), i = use(t, &index);
    if (type == null) type = kind != Ref ? kind_type(kind) : array.Type != null ? array.Type->Element : null;
    int to = type == null ? push(t, kind, null) : push_type(t, type);
    switch (kind) {
        case I1: EMIT(OP_LdElemI1, to, a, i) break;
        case U1: EMIT(OP_LdElemU1, to, a, i) break;
        case I2: EMIT(OP_LdElemI2, to, a, i) break;
        case U2: EMIT(OP_LdElemU2, to, a, i) break;
        case Struct: EMIT(OP_LdElemN, to, a, i, size_of(type)) break;
        default: EMIT(is32(stack_kind(kind)) ? OP_LdElem4 : OP_LdElem8, to, a, i)
    }
}
static void store_element(Translator* t, int kind, Type* type) {
    Entry value = pop(t), index = pop(t), array = pop(t);
    int a = use(t, &array), i = use(t, &index), from = use_as(t, &value, type != null ? type : kind_type(kind));
    switch (kind) {
        case I1: case U1: EMIT(OP_StElem1, a, i, from) break;
        case I2: case U2: EMIT(OP_StElem2, a, i, from) break;
        case Ref: EMIT(OP_StElemRef, a, i, from) break;
        case Struct: EMIT(OP_StElemN, a, i, from, size_of(type)) break;
        default: EMIT(is32(stack_kind(kind)) ? OP_StElem4 : OP_StElem8, a, i, from)
    }
    t->lastResult = -1;
}

/* ---- Static fields ---- */

static void emit_init_class(Translator* t, Type* type) {
    Target* current = t->r.Method;
    if ((type->Flags & TypeInterpreted) && type != current->Owner) {
        if (!(type->Flags & TypeLoaded)) cb.Load(type);
        if (!(type->Flags & TypeCctorDone)) EMIT(OP_InitClass, data(t, type->Handle))
    }
    else if (type == current->Owner && !(type->Flags & TypeCctorDone) && (current->Flags & MethodStatic) && !(current->Flags & MethodCctor)) EMIT(OP_InitClass, data(t, type->Handle))
    t->lastResult = -1;
}
static void load_absolute(Translator* t, int op, void* address, int slot) { EMIT(op, slot, LOW(address), HIGH(address)) }
static void store_absolute(Translator* t, int op, void* address, int slot) { EMIT(op, LOW(address), HIGH(address), slot) }

static void load_static_address(Translator* t, Field* field) {
    if (field->Flags & FieldHost) {
        if (!(field->Flags & FieldInitOnly)) { fail(MakeStaticAddressOfApp, field, 0); return; }
        int to = push(t, ByRef, null);
        EMIT(OP_LdHostStaticA, to, data(t, field->Handle))
        return;
    }
    emit_init_class(t, field->Owner);
    if (field->Address != null || field->Type->Kind == Ref) {
        int to = push(t, ByRef, null);
        emit_address(t, to, field->Address != null ? field->Address : field->Reference);
        return;
    }
    cb.StaticStructs(field->Owner);
    int to = push(t, ByRef, null);
    load_absolute(t, IS32 ? OP_LdAbs4 : OP_LdAbs8, field->Reference, to);
    EMIT(OP_LdFldA, to, to, PTR)
}
static int is_plain_static(Field* field) { return field->Address != null && !is_small(field->Type->Kind) && field->Type->Kind != Struct; }
static void load_static(Translator* t, Field* field) {
    Type* type = field->Type;
    if (field->Flags & FieldHost) { int to = push_type(t, type); EMIT(OP_LdHostStatic, to, data(t, field->Handle)) return; }
    if (type->Kind == Ref) { emit_init_class(t, field->Owner); load_absolute(t, IS32 ? OP_LdAbs4 : OP_LdAbs8, field->Reference, push_type(t, type)); return; }
    if (is_plain_static(field)) { emit_init_class(t, field->Owner); load_absolute(t, is32(stack_kind(type->Kind)) ? OP_LdAbs4 : OP_LdAbs8, field->Address, push_type(t, type)); return; }
    load_static_address(t, field);
    load_field(t, pop(t), type, 0);
}
static void store_static(Translator* t, Field* field) {
    Entry value = pop(t);
    Type* type = field->Type;
    if (field->Flags & FieldHost) { int from = use_as(t, &value, type); EMIT(OP_StHostStatic, data(t, field->Handle), from) return; }
    emit_init_class(t, field->Owner);
    int from = use_as(t, &value, type);
    if (type->Kind == Ref) { store_absolute(t, OP_StAbsRef, field->Reference, from); t->lastResult = -1; return; }
    if (is_plain_static(field)) { store_absolute(t, is32(stack_kind(type->Kind)) ? OP_StAbs4 : OP_StAbs8, field->Address, from); t->lastResult = -1; return; }
    add_entry(t, value);
    load_static_address(t, field);
    Entry address = pop(t);
    pop(t);
    value.IsConst = value.IsWide = 0;
    value.AddressOf = -1;
    value.Alias = from == value.Offset ? -1 : from;
    if (is_small(type->Kind) || is_float(type->Kind) || type->Kind == I || type->Kind == U) { value.Type = type; value.Kind = (byte)stack_kind(type->Kind); }
    store_field(t, address, value, type, 0);
}

/* ---- Arithmetic ---- */

static int result_kind(int a, int b) {
    if (a == R8 || b == R8) return R8;
    if (a == R4) return R4;
    if (a == ByRef || b == ByRef) return a == b ? I : ByRef;
    return a == I4 ? b : a;
}
static int to_width(Translator* t, const Entry* e, int kind) {
    int from = use(t, e);
    if (is32(e->Kind) == is32(kind) || (e->IsConst && !is32(e->Kind))) return from;
    EMIT(OP_ConvI4I8, e->Offset, from)
    return e->Offset;
}
#define SWAP(a, b) { Entry swapped = a; a = b; b = swapped; }

static void binary(Translator* t, int op, int immediate) {
    Entry b = pop(t), a = pop(t);
    int kind = result_kind(a.Kind, b.Kind);
    if ((op == OP_AddI4 || op == OP_MulI4) && (a.IsConst || a.IsWide) && !b.IsConst && !b.IsWide) SWAP(a, b)
    if (kind == R8 && a.Kind == b.Kind && (a.IsWide || b.IsWide) && op != OP_RemI4) {
        /* Two constants are not worth the trouble: the C# compiler computes those. */
        int constant = op == OP_AddI4 ? OP_AddR8K : op == OP_SubI4 ? (b.IsWide ? OP_SubR8K : OP_RSubR8K) : op == OP_MulI4 ? OP_MulR8K : b.IsWide ? OP_DivR8K : OP_RDivR8K;
        int operand = use(t, b.IsWide ? &a : &b);
        int64_t bits = b.IsWide ? b.Bits : a.Bits;
        int to = push(t, kind, null);
        EMIT(constant, to, operand, (int)bits, (int)(bits >> 32))
        return;
    }
    if (immediate != 0 && b.IsConst && is32(kind)) { int from = use(t, &a), to = push(t, kind, null); EMIT(immediate, to, from, b.Const) return; }
    if (is_float(kind)) {
        int fa = to_float(t, &a, kind), fb = to_float(t, &b, kind), to = push(t, kind, null);
        EMIT(op + (kind == R4 ? OP_AddR4 - OP_AddI4 : OP_AddR8 - OP_AddI4), to, fa, fb)
        return;
    }
    if (b.IsConst && is32(kind) && (op == OP_AddI4 || op == OP_SubI4 || op == OP_MulI4)) {
        int from = use(t, &a), to = push(t, kind, null);
        EMIT(op == OP_MulI4 ? OP_MulI4Imm : OP_AddI4Imm, to, from, op == OP_SubI4 ? -b.Const : b.Const)
        return;
    }
    int ia = to_width(t, &a, kind), ib = to_width(t, &b, kind), to = push(t, kind, null);
    EMIT(is32(kind) ? op : op + (OP_AddI8 - OP_AddI4), to, ia, ib)
}

static void binary_int(Translator* t, int op4, int op8, int immediate) {
    Entry b = pop(t), a = pop(t);
    int kind = result_kind(a.Kind, b.Kind);
    if (immediate != 0 && a.IsConst && !b.IsConst) SWAP(a, b) /* "And", "or" and "xor". */
    if (immediate != 0 && b.IsConst && is32(kind)) { int from = use(t, &a), to = push(t, kind, null); EMIT(immediate, to, from, b.Const) return; }
    int ia = to_width(t, &a, kind), ib = to_width(t, &b, kind);
    Type* type = a.Type == b.Type && (op4 == OP_AndI4 || op4 == OP_OrI4 || op4 == OP_XorI4) ? a.Type : null;
    int to = push(t, kind, type);
    EMIT(is32(kind) ? op4 : op8, to, ia, ib)
}

static void shift(Translator* t, int op4, int op8, int immediate) {
    Entry b = pop(t), a = pop(t);
    if (b.IsConst && is32(a.Kind)) { int value = use(t, &a), to = push(t, a.Kind, null); EMIT(immediate, to, value, b.Const) return; }
    int from = use(t, &a), amount = use(t, &b), to = push(t, a.Kind, null);
    EMIT(is32(a.Kind) ? op4 : op8, to, from, amount)
}

static void compare(Translator* t, int i4, int i8, int r4, int r8) {
    Entry b = pop(t), a = pop(t);
    int ia, ib, op;
    if (is_float(a.Kind)) {
        int kind = result_kind(a.Kind, b.Kind);
        ia = to_float(t, &a, kind); ib = to_float(t, &b, kind);
        op = kind == R4 ? r4 : r8;
    } else {
        int kind = is32(a.Kind) ? b.Kind : a.Kind;
        ia = to_width(t, &a, kind); ib = to_width(t, &b, kind);
        op = is32(kind) ? i4 : i8;
    }
    int to = push(t, I4, known[KnownBoolean]);
    EMIT(op, to, ia, ib)
}

/* Makes one instruction of "i += n; if (i < count) goto start". The first round of the loop jumps to the comparison, so
   that stays there too. */
static void end_loop(Translator* t, int i4) {
    int compare = t->codeCount - 4, add = compare - 4;
    int* code = t->code;
    if (error || add < 0 || t->addStart != add || t->r.InlineArgs >= 0) return;
    int local = code[add + 1];
    if (code[add + 2] != local && (code[add] != OP_AddI4 || code[add + 3] != local)) return;
    if (code[compare + 1] != local || (code[compare] != i4 && code[compare] != i4 + 1)) return;
    int isConst = code[compare] == i4 + 1, step = code[add + 2] == local ? code[add + 3] : code[add + 2], both;
    if (code[add] == OP_AddI4) both = i4 == OP_BltI4 ? OP_AddVBltI4 : i4 == OP_BleI4 ? OP_AddVBleI4 : 0;
    else both = i4 == OP_BltI4 ? OP_AddBltI4 : i4 == OP_BleI4 ? OP_AddBleI4 : i4 == OP_BgtI4 ? OP_AddBgtI4 : i4 == OP_BgeI4 ? OP_AddBgeI4 : i4 == OP_BneI4 ? OP_AddBneI4 : 0;
    if (both == 0) return;
    int old0 = code[compare], old1 = code[compare + 1], old2 = code[compare + 2];
    int target = t->fixups[--t->fixupCount].IL;
    t->codeCount = add;
    emit_word(t, isConst ? both + 1 : both); emit_word(t, local); emit_word(t, step); emit_word(t, old2);
    emit_target(t, target);
    emit_target(t, t->r.Next);
    for (int i = 0; i <= t->r.Offset; i++) if (t->codeAt[i] == compare) t->codeAt[i] = t->codeCount;
    emit_word(t, old0); emit_word(t, old1); emit_word(t, old2);
    emit_target(t, target);
    t->addStart = -1;
}

/* "r4" is the index of the comparison of floating point numbers: for each type those branches are in this order, each
   followed by the one for the opposite. */
enum { FCeq = 0, FCgt = 2, FClt = 4, FCgtUn = 6, FCltUn = 8, FNot = 1 };
static void branch(Translator* t, int target, int i4, int i8, int index) {
    Entry b = pop(t), a = pop(t);
    flush(t);
    save_label(t, target);
    if (is_float(a.Kind)) {
        int kind = result_kind(a.Kind, b.Kind);
        if (b.IsWide && kind == R8 && a.Kind == R8) { int from = use(t, &a); EMIT(OP_BrCeqR8K + index, from, (int)b.Bits, (int)(b.Bits >> 32)) }
        else { int fa = to_float(t, &a, kind), fb = to_float(t, &b, kind); EMIT((kind == R4 ? OP_BrCeqR4 : OP_BrCeqR8) + index, fa, fb) }
    } else {
        int kind = is32(a.Kind) ? b.Kind : a.Kind;
        if (b.IsConst && is32(kind)) { int from = use(t, &a); EMIT(i4 + 1, from, b.Const) } /* The variants with a constant follow. */
        else { int ia = to_width(t, &a, kind), ib = to_width(t, &b, kind); EMIT(is32(kind) ? i4 : i8, ia, ib) }
    }
    emit_target(t, target);
    t->lastResult = -1;
    if (target <= t->r.Offset) end_loop(t, i4);
}
static void branch_if(Translator* t, int target, int sense) {
    Entry value = pop(t);
    flush(t);
    save_label(t, target);
    int from = use(t, &value);
    EMIT(is32(value.Kind) ? (sense ? OP_BrTrueI4 : OP_BrFalseI4) : sense ? OP_BrTrueI8 : OP_BrFalseI8, from)
    emit_target(t, target);
    t->lastResult = -1;
}

static int convert(Translator* t, int op) {
    static const struct { uint16_t Op; byte To, IsUnsigned, IsChecked; } s_conversions[] = {
        { 0x67, I1, 0, 0 }, { 0xD2, U1, 0, 0 }, { 0x68, I2, 0, 0 }, { 0xD1, U2, 0, 0 }, { 0x69, I4, 0, 0 }, { 0x6D, U4, 0, 0 }, { 0x6A, I8, 0, 0 }, { 0x6E, U8, 0, 0 },
        { 0xD3, I, 0, 0 }, { 0xE0, U, 0, 0 }, { 0x6B, R4, 0, 0 }, { 0x6C, R8, 0, 0 }, { 0x76, R8, 1, 0 },
        { 0xB3, I1, 0, 1 }, { 0xB4, U1, 0, 1 }, { 0xB5, I2, 0, 1 }, { 0xB6, U2, 0, 1 }, { 0xB7, I4, 0, 1 }, { 0xB8, U4, 0, 1 }, { 0xB9, I8, 0, 1 }, { 0xBA, U8, 0, 1 },
        { 0xD4, I, 0, 1 }, { 0xD5, U, 0, 1 },
        { 0x82, I1, 1, 1 }, { 0x83, I2, 1, 1 }, { 0x84, I4, 1, 1 }, { 0x85, I8, 1, 1 }, { 0x86, U1, 1, 1 }, { 0x87, U2, 1, 1 }, { 0x88, U4, 1, 1 }, { 0x89, U8, 1, 1 },
        { 0x8A, I, 1, 1 }, { 0x8B, U, 1, 1 } };
    int found = -1;
    for (int i = 0; i < (int)(sizeof(s_conversions) / sizeof(s_conversions[0])); i++) if (s_conversions[i].Op == op) { found = i; break; }
    if (found < 0) return 0;
    int to = s_conversions[found].To, isUnsigned = s_conversions[found].IsUnsigned, isChecked = s_conversions[found].IsChecked;

    Entry value = pop(t);
    int width = to == I ? (IS32 ? I4 : I8) : to == U ? (IS32 ? U4 : U8) : to;
    int from = is_float(value.Kind) ? value.Kind : is32(value.Kind) ? I4 : I8;
    if (value.IsConst && from == I4 && !isChecked && !isUnsigned && (width == I8 || width == U8 || width == R8)) {
        int64_t bits = width == I8 ? value.Const : (int64_t)(uint32_t)value.Const;
        if (width == R8) { double d = value.Const; __builtin_memcpy(&bits, &d, 8); }
        push_wide(t, to, bits);
        return 1;
    }
    int source = use(t, &value);
    Type* type = is_small(to) ? kind_type(to) : null;
    if (isChecked) {
        int sourceKind = !isUnsigned ? from : from == I4 ? U4 : from == I8 ? U8 : from, target = push(t, to, type);
        EMIT(OP_ConvOvf, target, source, sourceKind | width << 8)
        return 1;
    }
    int target = push(t, to, type);
    if (is_float(from)) {
        int r4 = from == R4;
        if (width == from) EMIT(r4 ? OP_Mov4 : OP_Mov8, target, source)
        else if (is_float(width)) EMIT(r4 ? OP_ConvR4R8 : OP_ConvR8R4, target, source)
        else if (width == I8) EMIT(r4 ? OP_ConvR4I8 : OP_ConvR8I8, target, source)
        else if (width == U8) EMIT(r4 ? OP_ConvR4U8 : OP_ConvR8U8, target, source)
        else if (width == U4) EMIT(r4 ? OP_ConvR4U4 : OP_ConvR8U4, target, source)
        else {
            EMIT(r4 ? OP_ConvR4I4 : OP_ConvR8I4, target, source)
            if (is_small(width)) emit_narrow(t, width, target, target);
        }
    }
    else if (from == I4 && (width == I8 || width == U8)) EMIT(width == I8 ? OP_ConvI4I8 : OP_ConvU4I8, target, source)
    else if (from == I4 && is_float(width)) EMIT(width == R4 ? (isUnsigned ? OP_ConvU4R4 : OP_ConvI4R4) : isUnsigned ? OP_ConvU4R8 : OP_ConvI4R8, target, source)
    else if (from == I8 && is_float(width)) EMIT(width == R4 ? (isUnsigned ? OP_ConvU8R4 : OP_ConvI8R4) : isUnsigned ? OP_ConvU8R8 : OP_ConvI8R8, target, source)
    else if ((from == I4 && (width == I4 || width == U4)) || (from == I8 && (width == I8 || width == U8))) {
        /* Nothing changes, so this can stay a copy of a local. */
        pop(t);
        value.Kind = (byte)stack_kind(to);
        value.Type = null;
        value.Token = null;
        if (value.IsConst || value.AddressOf >= 0) { value.IsConst = value.IsWide = 0; value.AddressOf = -1; }
        add_entry(t, value);
    }
    else if (from == I8 && (width == I4 || width == U4)) EMIT(OP_ConvI8I4, target, source)
    else emit_narrow(t, width, target, source); /* The low bytes of an I8 are where those of an I4 are. */
    return 1;
}

/* ---- Control flow out of blocks ---- */

static void emit_return(Translator* t) {
    Type* type = t->method->Return;
    if (type->Kind == Void) { EMIT0(OP_Ret) return; }
    Entry value = pop(t);
    int from = use_as(t, &value, type);
    if (type->Kind == Struct) EMIT(OP_RetMovN, from, size_of(type))
    else EMIT(is32(stack_kind(type->Kind)) ? OP_RetMov4 : OP_RetMov8, from)
}
static void leave(Translator* t, int target) {
    t->count = 0;
    for (int i = 0; i < t->r.ClauseCount; i++) {
        Clause* c = &t->clauses[i];
        if (c->Kind != 2 || t->r.Offset < c->TryStart || t->r.Offset >= c->TryEnd || (target >= c->TryStart && target < c->TryEnd)) continue;
        EMIT0(OP_CallFinally)
        emit_target(t, c->HandlerStart);
        emit_word(t, c->Slot);
    }
    emit_region(t, target);
    save_label(t, target);
    EMIT0(OP_Br)
    emit_target(t, target);
}

/* ---- Calls ---- */

/* A conversion changes a value in its slot, so the copies of it that are still to be made have to come first. */
static void copy_aliases(Translator* t, int first) { for (int i = first; i < t->count; i++) if (t->stack[i].Alias >= t->stack[first].Offset) materialize(t, i); }

/* Puts the arguments of a call in consecutive slots, with the types that the method expects. */
static int prepare_arguments(Translator* t, Type** parameters, int parameterCount, int hasThis) {
    int count = parameterCount + (hasThis ? 1 : 0), first = t->count - count;
    if (first < 0 || (t->r.InlineArgs >= 0 && first < t->r.InlineArgs)) { fail(MakeInvalid, null, 0); return t->stackBase; }
    int start = count == 0 ? top(t) : t->stack[first].Offset;
    copy_aliases(t, first);
    for (int i = 0; i < count; i++) {
        int parameter = hasThis ? i - 1 : i;
        if (parameter >= 0 && parameters[parameter]->Kind != Struct) {
            Entry e = t->stack[first + i];
            int from = use_as(t, &e, parameters[parameter]);
            if (from != e.Offset) emit_move(t, stack_kind(parameters[parameter]->Kind), parameters[parameter], e.Offset, from);
        }
        else materialize(t, first + i);
    }
    t->count = first;
    return start;
}
static void push_result(Translator* t, Type* type) {
    if (type->Kind != Void) push_type(t, type);
    else t->frameSize = max(t->frameSize, top(t) + 8);
    t->lastResult = -1;
}

static int plain_size(Type* type, void* table, uint32_t mask) { (void)type; uint32_t flags = *(uint32_t*)table; return (flags & mask) == 0 ? ((int*)table)[1] : 0; }
#define HAS_FINALIZER 0x00100000u
#define REQUIRES_ALIGN8 (IS32 ? 0x1000u : 0)
static void emit_new_object(Translator* t, int to, Type* type, void* table) {
    /* The loop allocates the object itself, unless it has a finalizer or needs to be aligned. */
    EMIT(OP_NewObject, to, data(t, type->Handle), LOW(table), HIGH(table), plain_size(type, table, HAS_FINALIZER | REQUIRES_ALIGN8))
}
static void emit_box(Translator* t, int to, int from, Type* type) {
    void* table = type->Flags & TypeNullable ? null : table_of(type);
    EMIT(OP_Box, to, from, data(t, type->Handle), LOW(table), HIGH(table), table == null ? 0 : plain_size(type, table, REQUIRES_ALIGN8), size_of(type))
}
static void emit_unbox_any(Translator* t, int to, int from, Type* type) {
    void* table = is_value(type) && !(type->Flags & TypeNullable) ? table_of(type) : null;
    EMIT(OP_UnboxAny, to, from, data(t, type->Handle), LOW(table), HIGH(table), type->Kind, table == null ? 0 : size_of(type))
}
static void emit_new_array(Translator* t, int to, Type* type, int length) {
    void* table = table_of(type);
    if (IS32) { size_of(type->Element); if (type->Element->Kind == Struct ? type->Element->Align == 8 : size_of(type->Element) == 8) table = null; }
    EMIT(OP_NewArray, to, data(t, type->Handle), length, LOW(table), HIGH(table))
}
/* The exact type that the loop can look for, or zero if only the slow path knows. */
static void emit_cast(Translator* t, int op, int to, int from, Type* type) {
    void* table = type->Kind == Ref && !(type->Flags & (TypeInterface | TypeParameter)) ? table_of(type) : null;
    EMIT(op, to, from, data(t, type->Handle), LOW(table), HIGH(table))
}

static void load_self(Translator* t, int index) { materialize(t, index); int slot = t->stack[index].Offset; EMIT(IS32 ? OP_LdFld4 : OP_LdFld8, slot, slot, 0) }
static void box_self(Translator* t, int index, Type* type) {
    materialize(t, index);
    int slot = t->stack[index].Offset, temp = top(t), kind = type->Kind;
    t->frameSize = max(t->frameSize, temp + align8(size_of(type)));
    if (kind == Struct) EMIT(OP_LdFldN, temp, slot, 0, size_of(type))
    else EMIT(kind == I1 || kind == U1 ? OP_LdFldU1 : kind == I2 || kind == U2 ? OP_LdFldU2 : is32(stack_kind(kind)) ? OP_LdFld4 : OP_LdFld8, temp, slot, 0)
    emit_box(t, slot, temp, type);
}
static void call_delegate(Translator* t, Target* invoke) {
    int args = prepare_arguments(t, invoke->Parameters, invoke->Count, 1);
    t->frameSize = max(t->frameSize, 2 * top(t) - args + 32 + align8(size_of(invoke->Return))); /* Room for a copy of the arguments. */
    EMIT(OP_CallDelegate, args, data(t, invoke->Handle))
    push_result(t, invoke->Return);
}
static void emit_call_host(Translator* t, int args, Target* method) {
    if (method->Shape < 0 || (is_value(method->Owner) && !(method->Flags & MethodStatic))) { EMIT(OP_CallHost, args, data(t, method->Handle)) return; }
    t->isLeaf = 0;
    EMIT(OP_CallDirect, args, data(t, method->Handle), method->CallInfo, LOW(method->Code), HIGH(method->Code))
}
static void emit_call(Translator* t, int args, Target* target) { EMIT(OP_Call, args, data(t, target->Handle), target->Id) }

static void call_host(Translator* t, Target* method, int isVirtual, Type* constrained) {
    if (!(method->Flags & MethodCallable)) { fail(MakeNoCode, method, 0); return; }
    if (method->Flags & MethodInvoke) { call_delegate(t, method); return; }
    int dispatch = isVirtual && (method->Flags & MethodDispatch);
    if (constrained != null) {
        int self = t->count - 1 - method->Count;
        if (self < 0) { fail(MakeInvalid, null, 0); return; }
        if (!is_value(constrained)) load_self(t, self);
        else {
            if (constrained->Flags & TypeInterpreted) {
                Target* target = cb.FindOverride(constrained, method);
                if (target != null) {
                    int direct = prepare_arguments(t, target->Parameters, target->Count, 1);
                    emit_call(t, direct, target);
                    push_result(t, target->Return);
                    return;
                }
            } else {
                void* code = cb.FindUnboxed(constrained, method);
                if (code != null) {
                    int unboxed = prepare_arguments(t, method->Parameters, method->Count, 1);
                    EMIT(OP_LdFldA, unboxed, unboxed, -PTR)
                    t->isLeaf = 0;
                    EMIT(OP_CallDirect, unboxed, data(t, method->Handle), method->CallInfo, LOW(code), HIGH(code))
                    push_result(t, method->Return);
                    return;
                }
            }
            int args = prepare_arguments(t, method->Parameters, method->Count, 1);
            int first = data(t, method->Handle), second = data(t, constrained->Handle);
            EMIT(OP_CallHostConstrained, args, first, second)
            push_result(t, method->Return);
            return;
        }
    }
    int start = prepare_arguments(t, method->Parameters, method->Count, !(method->Flags & MethodStatic));
    if (dispatch) EMIT(OP_CallHostVirt, start, data(t, method->Handle), method->Key)
    else emit_call_host(t, start, method);
    push_result(t, method->Return);
}

/* Calls that are instructions here, for speed or because compiled code treats them in a special way. */
static int intrinsic(Translator* t, Target* method) {
    if (method->Intrinsic == NoIntrinsic) return 0;
    Entry* last = method->Intrinsic == ConstantResult ? null : peek(t, 0);
    int what = last == null || last->Token == null ? 0 : *(int*)last->Token;
    switch (method->Intrinsic) {
        case TypeFromHandle: {
            if (what != IsType) return 0;
            Type* type = last->Token;
            pop(t);
            if (type->RuntimeHandle == 0) type->RuntimeHandle = cb.RuntimeType(type);
            int to = push(t, Ref, known[KnownType]);
            EMIT(OP_LdData, to, data(t, type->RuntimeHandle))
            return 1;
        }
        case InitializeArray: {
            if (what != IsField) return 0;
            Field* field = last->Token;
            pop(t);
            int from = use_pop(t);
            EMIT(OP_InitArray, from, data(t, field->Handle))
            return 1;
        }
        case CreateSpan: {
            if (what != IsField) return 0;
            Field* field = last->Token;
            pop(t);
            int to = push_type(t, method->Return);
            emit_address(t, to, field->Address);
            EMIT(OP_Ldc4, to + PTR, size_of(field->Type) / method->IntrinsicValue)
            t->lastResult = -1;
            return 1;
        }
        case ConstantResult: push_const(t, method->IntrinsicValue); return 1;
        case GetChars: {
            Entry index = pop(t), s = pop(t);
            int from = use(t, &s), i = use(t, &index), to = push(t, U2, known[KnownChar]);
            EMIT(OP_LdChar, to, from, i)
            return 1;
        }
        case GetLength: { int from = use_pop(t), to = push(t, I4, null); EMIT(OP_LdLen, to, from) return 1; }
        case ObjectCtor: pop(t); return 1;
        case MathSqrt: { Entry value = pop(t); int from = to_float(t, &value, R8), to = push(t, R8, null); EMIT(OP_SqrtR8, to, from) return 1; }
    }
    return 0;
}

static int try_inline(Translator* t, Target* target, int checkNull);

static void fill(Type** types, int count, Type* type) { for (int i = 0; i < count; i++) types[i] = type; }

static void call_array(Translator* t, Target* method) {
    int rank = method->Count, count = method->Intrinsic == 1 ? rank + 1 : rank;
    Type *element = method->Owner->Element, **parameters = arena(t, count * sizeof(Type*));
    fill(parameters, rank, known[KnownInt32]);
    if (count != rank) parameters[rank] = element;
    int args = prepare_arguments(t, parameters, count, 1);
    EMIT(OP_ArrayCall, args, data(t, method->Handle), rank)
    push_result(t, method->Intrinsic == 1 ? known[KnownVoid] : method->Intrinsic == 0 ? element : by_ref(element));
}

static void call(Translator* t, Target* target, int isVirtual) {
    Type* constrained = t->constrained;
    t->constrained = null;
    if (target == null) return;
    if (target->What == IsArrayMethod) { call_array(t, target); return; }
    if (target->What == IsAsyncCall) {
        Type** references = arena(t, target->Count * sizeof(Type*));
        fill(references, target->Count, known[KnownIntPtr]);
        int args = prepare_arguments(t, references, target->Count, 1);
        EMIT(OP_CallAsync, args, data(t, target->Handle))
        push_result(t, known[KnownVoid]);
        return;
    }
    if (target->What == IsHostMethod) { if (constrained != null || !intrinsic(t, target)) call_host(t, target, isVirtual, constrained); return; }
    if (target->What != IsInterpretedMethod) { fail(MakeInvalid, null, 0); return; }
    if (target->Flags & MethodInvoke) { call_delegate(t, target); return; }

    int isDirect = !isVirtual || !(target->Flags & MethodVirtual);
    if (constrained != null) {
        int self = t->count - 1 - target->Count;
        if (self < 0) { fail(MakeInvalid, null, 0); return; }
        if (!is_value(constrained)) load_self(t, self);
        else if (constrained->Flags & TypeInterpreted) {
            Target* found = cb.FindOverride(constrained, target);
            if (found != null) target = found;
            isDirect = target->Owner == constrained;
            if (!isDirect) box_self(t, self, constrained);
        }
        else box_self(t, self, constrained);
    }
    if (isDirect && try_inline(t, target, isVirtual)) return;
    int args = prepare_arguments(t, target->Parameters, target->Count, !(target->Flags & MethodStatic));
    if (target->Flags & MethodStatic) emit_init_class(t, target->Owner);
    if (isDirect && isVirtual) EMIT(OP_LdFldA, top(t), args, 0) /* A null check. */
    if (isDirect) emit_call(t, args, target);
    else EMIT(OP_CallVirt, args, data(t, target->Handle), target->Id)
    push_result(t, target->Return);
}

/* ---- Inlining ---- */

/* Whether the method is short and runs from its first instruction to its last one. */
static int can_inline(Translator* t, Target* target, Body* body) {
    enum { MaxDepth = 4, MaxSize = 40 };
    if (t->inlineDepth >= MaxDepth || target->Rva == 0 || (target->Flags & MethodNoInline) || !meta_body(target->Context->Image, target->Rva, body)) return 0;
    if (body->RegionCount != 0 || body->Length > MaxSize) return 0;
    const byte *p = body->Il, *end = p + body->Length;
    while (p < end) {
        int op = read_op(&p);
        switch (op) {
            case 0x2A: return p == end;
            case 0x45: case 0x10: case 0xFE0B: case 0xFE0F: case 0x7A: case 0xFE1A: case 0x27: case 0xDC: case 0xFE11: return 0;
        }
        if (branch_size(op)) return 0;
        p += operand_size(op);
    }
    return 0;
}

static int instruction(Translator* t, int reachable);

static void inline_body(Translator* t, Target* target, int checkNull, const Body* body) {
    int isStatic = (target->Flags & MethodStatic) != 0, count = target->Count + !isStatic, first = t->count - count;
    if (first < 0 || (t->r.InlineArgs >= 0 && first < t->r.InlineArgs)) { fail(MakeInvalid, null, 0); return; }
    Type** args = arena(t, count * sizeof(Type*));
    if (!isStatic) args[0] = is_value(target->Owner) ? by_ref(target->Owner) : target->Owner;
    for (int i = 0; i < target->Count; i++) args[i + !isStatic] = target->Parameters[i];
    int start = count == 0 ? top(t) : t->stack[first].Offset;
    Type** locals;
    int localCount = read_locals(t, target->Context, body, &locals);
    if (isStatic) emit_init_class(t, target->Owner);
    t->r = (Reading){ .Method = target, .Context = target->Context, .Args = args, .Locals = locals, .ArgCount = count, .LocalCount = localCount,
        .InlineArgs = t->r.InlineArgs, .Next = t->r.Next, .Offset = t->r.Offset, .Il = body->Il, .Length = (int)body->Length };
    find_targets(t);
    copy_aliases(t, first);

    /* The arguments stay on the stack while the method runs, as its locals. They get the types that it expects. */
    t->r.ArgOffsets = arena(t, count * sizeof(int));
    for (int i = 0; i < count; i++) {
        Entry e = t->stack[first + i];
        Type* type = args[i];
        t->r.ArgOffsets[i] = e.Offset;
        int isThis = i == 0 && !isStatic;
        int isConst = (e.IsConst && is32(stack_kind(type->Kind)) && type->Kind != R4 && (!is_small(type->Kind) || fits(e.Const, type->Kind))) || (e.IsWide && stack_kind(type->Kind) == e.Kind);
        if (!isThis && type->Kind != Struct && !isConst && e.AddressOf < 0 && use_as(t, &e, type) == e.Offset) { e.Alias = -1; e.IsConst = e.IsWide = 0; }
        if (type->Kind != Struct) e.Kind = (byte)stack_kind(type->Kind);
        e.Type = type;
        t->stack[first + i] = e;
        if (t->r.ArgAddressed[i]) materialize(t, first + i);
    }
    /* A field access checks that itself. */
    if (checkNull && !(body->Length > 2 && body->Il[0] == 0x02 && body->Il[1] == 0x7B)) {
        int self = use(t, &t->stack[first]);
        t->frameSize = max(t->frameSize, top(t) + 8);
        EMIT(OP_LdFldA, top(t), self, 0)
    }
    t->r.LocalOffsets = arena(t, localCount * sizeof(int));
    for (int i = 0; i < localCount; i++) {
        int to = t->r.LocalOffsets[i] = push_type(t, locals[i]);
        if (locals[i]->Kind == Struct) EMIT(OP_ZeroFrame, to, align8(size_of(locals[i])))
        else emit_long(t, to, 0);
    }
    t->lastResult = t->lastStart = -1;
    t->r.InlineArgs = first;
    t->inlineDepth++;
    const byte* ip = t->ip;
    t->ip = body->Il;
    while (t->ip < body->Il + body->Length - 1 && !error) { t->r.Offset = (int)(t->ip - body->Il); instruction(t, 1); }
    t->ip = ip;
    t->inlineDepth--;
    if (error) return;

    Type* returnType = target->Return;
    if (returnType->Kind == Void) { t->count = first; t->lastResult = t->lastStart = -1; return; }
    /* The result goes where the first argument was, unless it is a copy of something that stays. */
    Entry result = pop(t);
    int codeCount = t->codeCount, last = t->lastResult, lastStart = t->lastStart;
    int from = returnType->Kind == Struct || result.IsWide || result.AddressOf >= 0 ? use(t, &result) : use_as(t, &result, returnType);
    if (t->codeCount != codeCount) { last = t->lastResult; lastStart = t->lastStart; }
    t->count = first;
    int to = push_type(t, returnType);
    if (error) return;
    if (from >= start && from != to) {
        if (from == result.Offset && last >= 0 && last < t->codeCount && t->code[last] == from && returnType->Kind != Struct) { t->code[last] = to; t->lastResult = last; t->lastStart = lastStart; }
        else emit_move(t, stack_kind(returnType->Kind), returnType, to, from);
    }
    else if (from != to) { pop(t); add_entry(t, (Entry){ .Kind = (byte)stack_kind(returnType->Kind), .Type = returnType, .Offset = to, .Alias = from, .AddressOf = -1 }); }
}

/* Puts the instructions of a short method here instead of a call. Its arguments are on the stack. */
static int try_inline(Translator* t, Target* target, int checkNull) {
    Body body;
    if (!optimize || error || !can_inline(t, target, &body)) return 0;
    /* If something is missing that the method needs, it has to fail when it runs. */
    int count = t->count, last = t->lastStart >= 0 ? t->codeCount - t->lastStart : 0;
    Entry* oldStack = arena(t, count * sizeof(Entry));
    int* oldLast = arena(t, last * sizeof(int));
    __builtin_memcpy(oldStack, t->stack, count * sizeof(Entry));
    __builtin_memcpy(oldLast, t->code + t->codeCount - last, last * sizeof(int));
    int codeCount = t->codeCount, fixupCount = t->fixupCount, dataCount = t->dataCount, frameSize = t->frameSize, lastResult = t->lastResult, lastStart = t->lastStart, isLeaf = t->isLeaf;
    Reading reading = t->r;
    inline_body(t, target, checkNull, &body);
    t->r = reading;
    if (!error) return 1;
    error = 0;
    __builtin_memcpy(t->stack, oldStack, count * sizeof(Entry));
    t->count = count;
    t->constrained = null;
    t->codeCount = codeCount;
    __builtin_memcpy(t->code + codeCount - last, oldLast, last * sizeof(int));
    t->fixupCount = fixupCount; t->dataCount = dataCount; t->frameSize = frameSize; t->lastResult = lastResult; t->lastStart = lastStart; t->isLeaf = isLeaf;
    t->addStart = -1;
    return 0;
}

static int try_inline_constructor(Translator* t, Target* constructor, Type* type, int start, int self) {
    Body body;
    if (!can_inline(t, constructor, &body)) return 0;
    /* The stack: the new object, "this", the arguments. */
    int count = t->count, offset = self + 8;
    add_entry(t, (Entry){ .Kind = Ref, .Type = type, .Offset = start, .Alias = -1, .AddressOf = -1 });
    add_entry(t, (Entry){ .Kind = Ref, .Type = type, .Offset = self, .Alias = start, .AddressOf = -1 });
    for (int i = 0; i < constructor->Count; i++) {
        Type* parameter = constructor->Parameters[i];
        add_entry(t, (Entry){ .Kind = (byte)stack_kind(parameter->Kind), .Type = parameter, .Offset = offset, .Alias = -1, .AddressOf = -1 });
        offset += align8(size_of(parameter));
    }
    t->lastResult = t->lastStart = -1;
    if (try_inline(t, constructor, 0)) return 1;
    t->count = count;
    return 0;
}

static void new_object(Translator* t, Target* constructor) {
    if (constructor == null) return;
    Type* type = constructor->Owner;
    if (constructor->What == IsArrayMethod) {
        Type** lengths = arena(t, constructor->Count * sizeof(Type*));
        fill(lengths, constructor->Count, known[KnownInt32]);
        int args = prepare_arguments(t, lengths, constructor->Count, 0);
        EMIT(OP_ArrayCall, args, data(t, constructor->Handle), constructor->Count)
        push_result(t, type);
        return;
    }
    if (constructor->What == IsDelegateConstructor) {
        /* The instruction before this one was "ldftn" or "ldvirtftn". */
        Entry function = pop(t);
        if (function.Token == null || *(int*)function.Token < IsInterpretedMethod) { fail(MakeNoPointer, null, 0); return; }
        int target = materialized(t, pop(t)), first = data(t, type->Handle), second = data(t, cb.Make(MakeFunctionReference, function.Token, function.TokenVirtual));
        EMIT(OP_NewDelegate, target, first, second)
        push_type(t, type);
        t->lastResult = -1;
        return;
    }
    int isHost = constructor->What == IsHostMethod;
    if (constructor->Flags & MethodString) {
        int args = prepare_arguments(t, constructor->Parameters, constructor->Count, 0);
        EMIT(OP_NewString, args, data(t, constructor->Handle))
        push_result(t, type);
        return;
    }
    if (isHost && !(constructor->Flags & MethodCallable)) { fail(MakeNoCode, constructor, 0); return; }

    /* The result goes where the first argument is. "this" and the arguments go after it. */
    int start = prepare_arguments(t, constructor->Parameters, constructor->Count, 0), argSize = 0;
    for (int i = 0; i < constructor->Count; i++) argSize += align8(size_of(constructor->Parameters[i]));
    int self = start + (is_value(type) ? align8(size_of(type)) : 8);
    t->frameSize = max(t->frameSize, self + 8 + argSize + 8);
    if (argSize != 0) EMIT(OP_MovN, self + 8, start, argSize)
    emit_init_class(t, type);
    if (is_value(type)) {
        EMIT(OP_ZeroFrame, start, align8(size_of(type)))
        EMIT(OP_LdFrameA, self, start)
    } else {
        void* table = table_of(type);
        if (table == null) return;
        emit_new_object(t, start, type, table);
        if (!isHost && try_inline_constructor(t, constructor, type, start, self)) return;
        emit_move(t, Ref, null, self, start);
    }
    if (isHost) emit_call_host(t, self, constructor);
    else emit_call(t, self, constructor);
    push_result(t, type);
}

/* ---- Instructions ---- */

static uint32_t next4(Translator* t) { uint32_t value = read4(t->ip); t->ip += 4; return value; }
static uint32_t next2(Translator* t) { uint32_t value = read2(t->ip); t->ip += 2; return value; }
static Type* next_type(Translator* t) { return resolve_type(t->r.Context, next4(t)); }
static Target* next_method(Translator* t) { return resolve(t->r.Context, UseMethod, next4(t)); }
static Field* next_field(Translator* t) { Field* field = resolve(t->r.Context, UseField, next4(t)); if (field == null && !error) fail(MakeInvalid, null, 0); return field; }
static int next_target(Translator* t, int op) {
    int delta = branch_size(op) == 1 ? (int8_t)*t->ip++ : (int)next4(t);
    return (t->r.Next = (int)(t->ip - t->r.Il)) + delta;
}

/* Returns whether the next instruction can be reached from this one. */
static int instruction(Translator* t, int reachable) {
    Reading* r = &t->r;
    if (!reachable) { skip(&t->ip); return 0; } /* Dead code. Its stack is not known. */
    int op = read_op(&t->ip);
    if (r->ClauseCount != 0 && is_region_start(t, r->Offset)) emit_region(t, r->Offset);
    /* Then a struct does not have to be copied. */
    const byte* next = t->ip + operand_size(op);
    t->isFieldNext = next < r->Il + r->Length && !r->IsTarget[next - r->Il] && *next == 0x7B;
    switch (op) {
        case 0x00: case 0x01: case 0xFE13: case 0xFE14: case 0xFE1E: return 1;
        case 0xFE12: t->ip++; return 1;
        case 0xFE16: t->constrained = next_type(t); return 1;

        case 0x02: case 0x03: case 0x04: case 0x05: load_arg(t, op - 0x02); return 1;
        case 0x0E: load_arg(t, *t->ip++); return 1;
        case 0xFE09: load_arg(t, (int)next2(t)); return 1;
        case 0x10: store_arg(t, *t->ip++); return 1;
        case 0xFE0B: store_arg(t, (int)next2(t)); return 1;
        case 0x0F: case 0xFE0A: { int i = op == 0x0F ? *t->ip++ : (int)next2(t); if (i < r->ArgCount) push_address_of(t, r->ArgOffsets[i]); else fail(MakeInvalid, null, 0); return 1; }
        case 0x06: case 0x07: case 0x08: case 0x09: load_local(t, op - 0x06); return 1;
        case 0x11: load_local(t, *t->ip++); return 1;
        case 0xFE0C: load_local(t, (int)next2(t)); return 1;
        case 0x0A: case 0x0B: case 0x0C: case 0x0D: store_local(t, op - 0x0A); return 1;
        case 0x13: store_local(t, *t->ip++); return 1;
        case 0xFE0E: store_local(t, (int)next2(t)); return 1;
        case 0x12: case 0xFE0D: { int i = op == 0x12 ? *t->ip++ : (int)next2(t); if (i < r->LocalCount) push_address_of(t, r->LocalOffsets[i]); else fail(MakeInvalid, null, 0); return 1; }

        case 0x14: push_wide(t, Ref, 0); return 1;
        case 0x15: case 0x16: case 0x17: case 0x18: case 0x19: case 0x1A: case 0x1B: case 0x1C: case 0x1D: case 0x1E: push_const(t, op - 0x16); return 1;
        case 0x1F: push_const(t, (int8_t)*t->ip++); return 1;
        case 0x20: push_const(t, (int)next4(t)); return 1;
        case 0x21: case 0x23: { uint64_t low = next4(t), bits = low | (uint64_t)next4(t) << 32; push_wide(t, op == 0x21 ? I8 : R8, (int64_t)bits); return 1; }
        case 0x22: { int bits = (int)next4(t), to = push(t, R4, null); EMIT(OP_Ldc4, to, bits) return 1; }
        case 0x72: { int handle = (int)(intptr_t)resolve(r->Context, UseString, next4(t)), to = push(t, Ref, known[KnownString]); EMIT(OP_LdData, to, data(t, handle)) return 1; }
        case 0x25: push_copy(t, *peek(t, 0)); return 1;
        case 0x26: pop(t); return 1;

        case 0x58: binary(t, OP_AddI4, 0); return 1;
        case 0x59: binary(t, OP_SubI4, 0); return 1;
        case 0x5A: binary(t, OP_MulI4, 0); return 1;
        case 0x5B: { int c = peek(t, 0)->Const; binary(t, OP_DivI4, c != 0 && c != -1 ? OP_DivI4Imm : 0); return 1; }
        case 0x5D: { int c = peek(t, 0)->Const; binary(t, OP_RemI4, c != 0 && c != -1 ? OP_RemI4Imm : 0); return 1; }
        case 0x5C: binary_int(t, OP_DivUnI4, OP_DivUnI8, 0); return 1;
        case 0x5E: binary_int(t, OP_RemUnI4, OP_RemUnI8, 0); return 1;
        case 0x5F: binary_int(t, OP_AndI4, OP_AndI8, OP_AndI4Imm); return 1;
        case 0x60: binary_int(t, OP_OrI4, OP_OrI8, OP_OrI4Imm); return 1;
        case 0x61: binary_int(t, OP_XorI4, OP_XorI8, OP_XorI4Imm); return 1;
        case 0xD6: binary_int(t, OP_AddOvfI4, OP_AddOvfI8, 0); return 1;
        case 0xD7: binary_int(t, OP_AddOvfUnI4, OP_AddOvfUnI8, 0); return 1;
        case 0xDA: binary_int(t, OP_SubOvfI4, OP_SubOvfI8, 0); return 1;
        case 0xDB: binary_int(t, OP_SubOvfUnI4, OP_SubOvfUnI8, 0); return 1;
        case 0xD8: binary_int(t, OP_MulOvfI4, OP_MulOvfI8, 0); return 1;
        case 0xD9: binary_int(t, OP_MulOvfUnI4, OP_MulOvfUnI8, 0); return 1;
        case 0x62: shift(t, OP_ShlI4, OP_ShlI8, OP_ShlI4Imm); return 1;
        case 0x63: shift(t, OP_ShrI4, OP_ShrI8, OP_ShrI4Imm); return 1;
        case 0x64: shift(t, OP_ShrUnI4, OP_ShrUnI8, OP_ShrUnI4Imm); return 1;
        case 0x65: { Entry a = pop(t); int from = use(t, &a), to = push(t, a.Kind, null); EMIT(a.Kind == R4 ? OP_NegR4 : a.Kind == R8 ? OP_NegR8 : is32(a.Kind) ? OP_NegI4 : OP_NegI8, to, from) return 1; }
        case 0x66: { Entry a = pop(t); int from = use(t, &a), to = push(t, a.Kind, null); EMIT(is32(a.Kind) ? OP_NotI4 : OP_NotI8, to, from) return 1; }

        case 0xFE01: compare(t, OP_CeqI4, OP_CeqI8, OP_CeqR4, OP_CeqR8); return 1;
        case 0xFE02: compare(t, OP_CgtI4, OP_CgtI8, OP_CgtR4, OP_CgtR8); return 1;
        case 0xFE03: compare(t, OP_CgtUnI4, OP_CgtUnI8, OP_CgtUnR4, OP_CgtUnR8); return 1;
        case 0xFE04: compare(t, OP_CltI4, OP_CltI8, OP_CltR4, OP_CltR8); return 1;
        case 0xFE05: compare(t, OP_CltUnI4, OP_CltUnI8, OP_CltUnR4, OP_CltUnR8); return 1;

        case 0x2B: case 0x38: { int target = next_target(t, op); flush(t); save_label(t, target); EMIT0(OP_Br) emit_target(t, target); return 0; }
        case 0x2D: case 0x3A: branch_if(t, next_target(t, op), 1); return 1;
        case 0x2C: case 0x39: branch_if(t, next_target(t, op), 0); return 1;
        case 0x2E: case 0x3B: branch(t, next_target(t, op), OP_BeqI4, OP_BeqI8, FCeq); return 1;
        case 0x33: case 0x40: branch(t, next_target(t, op), OP_BneI4, OP_BneI8, FCeq | FNot); return 1;
        case 0x32: case 0x3F: branch(t, next_target(t, op), OP_BltI4, OP_BltI8, FClt); return 1;
        case 0x31: case 0x3E: branch(t, next_target(t, op), OP_BleI4, OP_BleI8, FCgtUn | FNot); return 1;
        case 0x30: case 0x3D: branch(t, next_target(t, op), OP_BgtI4, OP_BgtI8, FCgt); return 1;
        case 0x2F: case 0x3C: branch(t, next_target(t, op), OP_BgeI4, OP_BgeI8, FCltUn | FNot); return 1;
        case 0x37: case 0x44: branch(t, next_target(t, op), OP_BltUnI4, OP_BltUnI8, FCltUn); return 1;
        case 0x36: case 0x43: branch(t, next_target(t, op), OP_BleUnI4, OP_BleUnI8, FCgt | FNot); return 1;
        case 0x35: case 0x42: branch(t, next_target(t, op), OP_BgtUnI4, OP_BgtUnI8, FCgtUn); return 1;
        case 0x34: case 0x41: branch(t, next_target(t, op), OP_BgeUnI4, OP_BgeUnI8, FClt | FNot); return 1;
        case 0x45: {
            int count = (int)next4(t), end = (int)(t->ip - r->Il) + 4 * count;
            Entry value = pop(t);
            flush(t);
            int from = use(t, &value);
            EMIT(OP_Switch, from, count)
            while (count-- > 0) { int target = end + (int)next4(t); save_label(t, target); emit_target(t, target); }
            return 1;
        }

        case 0x2A: emit_return(t); return 0;
        case 0x7A: { int from = use_pop(t); EMIT(OP_Throw, from) return 0; }
        case 0xFE1A: { int slot = handler_slot(t, r->Offset); EMIT(OP_Rethrow, slot) return 0; }
        case 0xDC: { int slot = handler_slot(t, r->Offset); EMIT(OP_EndFinally, slot) return 0; }
        case 0xFE11: { int from = use_pop(t); EMIT(OP_EndFilter, from) return 0; }
        case 0xDE: case 0xDD: leave(t, next_target(t, op)); return 0;

#define INDIRECT(kind) load_field(t, pop(t), kind_type(kind), 0); return 1;
        case 0x46: INDIRECT(I1) case 0x47: INDIRECT(U1) case 0x48: INDIRECT(I2) case 0x49: INDIRECT(U2)
        case 0x4A: case 0x4B: INDIRECT(I4) case 0x4C: INDIRECT(I8) case 0x4D: INDIRECT(I) case 0x4E: INDIRECT(R4) case 0x4F: INDIRECT(R8) case 0x50: INDIRECT(Ref)
        case 0x71: { Type* type = next_type(t); load_field(t, pop(t), type, 0); return 1; }
        case 0x52: store_indirect(t, I1); return 1;
        case 0x53: store_indirect(t, I2); return 1;
        case 0x54: store_indirect(t, I4); return 1;
        case 0x55: store_indirect(t, I8); return 1;
        case 0xDF: store_indirect(t, I); return 1;
        case 0x56: store_indirect(t, R4); return 1;
        case 0x57: store_indirect(t, R8); return 1;
        case 0x51: store_indirect(t, Ref); return 1;
        case 0x81: { Type* type = next_type(t); Entry value = pop(t), to = pop(t); store_field(t, to, value, type, 0); return 1; }
        case 0x70: { Type* type = next_type(t); load_field(t, pop(t), type, 0); Entry value = pop(t), to = pop(t); store_field(t, to, value, type, 0); return 1; }
        case 0xFE15: {
            Type* type = next_type(t);
            Entry address = pop(t);
            if (address.AddressOf >= 0) EMIT(OP_ZeroFrame, address.AddressOf, size_of(type))
            else { int to = use(t, &address); EMIT(OP_InitObject, to, size_of(type)) }
            return 1;
        }
        case 0xFE17: case 0xFE18: { Entry size = pop(t), from = pop(t), to = pop(t); int a = use(t, &to), b = use(t, &from), c = use(t, &size); EMIT(op == 0xFE17 ? OP_CopyBlock : OP_InitBlock, a, b, c) return 1; }
        case 0xFE0F: { int size = use_pop(t), to = push(t, I, null); EMIT(OP_LocAlloc, to, size) return 1; }
        case 0xFE1C: push_const(t, size_of(next_type(t))); return 1;

        case 0x7B: {
            Field* field = next_field(t);
            if (field == null) return 1;
            Entry from = pop(t);
            if (field->Flags & FieldStatic) load_static(t, field);
            else if (from.Kind == Struct) load_frame_field(t, use(t, &from) + field->Offset, field->Type);
            else load_field(t, from, field->Type, field->Offset);
            return 1;
        }
        case 0x7C: {
            Field* field = next_field(t);
            if (field == null) return 1;
            Entry from = pop(t);
            if (from.AddressOf >= 0) push_address_of(t, from.AddressOf + field->Offset);
            else { int address = use(t, &from), to = push(t, ByRef, null); EMIT(OP_LdFldA, to, address, field->Offset) }
            return 1;
        }
        case 0x7D: { Field* field = next_field(t); if (field == null) return 1; Entry value = pop(t), to = pop(t); store_field(t, to, value, field->Type, field->Offset); return 1; }
        case 0x7E: { Field* field = next_field(t); if (field != null) load_static(t, field); return 1; }
        case 0x7F: { Field* field = next_field(t); if (field != null) load_static_address(t, field); return 1; }
        case 0x80: { Field* field = next_field(t); if (field != null) store_static(t, field); return 1; }

        case 0x8D: { Type* of = next_type(t), *type = array_of(of); if (type == null) return 1; int length = use_pop(t), to = push_type(t, type); emit_new_array(t, to, type, length); return 1; }
        case 0x8E: { int from = use_pop(t), to = push(t, I4, null); EMIT(OP_LdLen, to, from) return 1; } /* Never negative, so it can become an I8 later. */
        case 0x90: load_element(t, I1, null); return 1;
        case 0x91: load_element(t, U1, null); return 1;
        case 0x92: load_element(t, I2, null); return 1;
        case 0x93: load_element(t, U2, null); return 1;
        case 0x94: case 0x95: load_element(t, I4, null); return 1;
        case 0x96: load_element(t, I8, null); return 1;
        case 0x97: load_element(t, I, null); return 1;
        case 0x98: load_element(t, R4, null); return 1;
        case 0x99: load_element(t, R8, null); return 1;
        case 0x9A: load_element(t, Ref, null); return 1;
        case 0xA3: { Type* type = next_type(t); load_element(t, type->Kind, type); return 1; }
        case 0x9B: store_element(t, I, null); return 1;
        case 0x9C: store_element(t, I1, null); return 1;
        case 0x9D: store_element(t, I2, null); return 1;
        case 0x9E: store_element(t, I4, null); return 1;
        case 0x9F: store_element(t, I8, null); return 1;
        case 0xA0: store_element(t, R4, null); return 1;
        case 0xA1: store_element(t, R8, null); return 1;
        case 0xA2: store_element(t, Ref, null); return 1;
        case 0xA4: { Type* type = next_type(t); store_element(t, type->Kind, type); return 1; }
        case 0x8F: {
            Type* type = next_type(t);
            Entry index = pop(t), array = pop(t);
            int a = use(t, &array), i = use(t, &index), to = push(t, ByRef, null);
            EMIT(OP_LdElemA, to, a, i, size_of(type))
            return 1;
        }

        case 0x8C: { Type* type = next_type(t); if (is_value(type)) { int from = use_pop(t), to = push(t, Ref, type); emit_box(t, to, from, type); } return 1; }
        case 0x79: { Type* type = next_type(t); int from = materialized(t, pop(t)), to = push(t, ByRef, type); EMIT(OP_Unbox, to, from, data(t, type->Handle)) return 1; }
        case 0xA5: { Type* type = next_type(t); int from = use_pop(t), to = push_type(t, type); emit_unbox_any(t, to, from, type); return 1; }
        case 0x75: case 0x74: { Type* type = next_type(t); int from = use_pop(t), to = push(t, Ref, type); emit_cast(t, op == 0x75 ? OP_IsInst : OP_CastClass, to, from, type); return 1; }

        case 0xD0: {
            void* token = resolve(r->Context, UseToken, next4(t));
            if (token == null) return 1;
            if (*(int*)token == IsField) { int to = push(t, I, null); emit_address(t, to, null); }
            else { void* table = table_of(token); int to = push_type(t, known[KnownRuntimeTypeHandle]); emit_address(t, to, table); }
            peek(t, 0)->Token = token;
            t->lastResult = -1;
            return 1;
        }
        case 0xFE06: case 0xFE07: {
            Target* method = next_method(t);
            if (method == null) return 1;
            if (op == 0xFE07) pop(t);
            void* pointer = op == 0xFE06 ? cb.FunctionPointer(method) : null;
            int to = push(t, I, null);
            emit_address(t, to, pointer);
            peek(t, 0)->Token = method;
            peek(t, 0)->TokenVirtual = op == 0xFE07;
            return 1;
        }
        case 0x29: {
            const byte* p = signature_of(r->Context->Image, next4(t));
            int header = *p++, count = (int)read_number(&p), size = header & 0x20 ? 8 : 0;
            if ((header & 0xF) != 0 && (header & 0xF) != 5) { fail(MakeUnsupported, t->method, op); return 1; }
            Type *returnType = read_signature_type(t, r->Context, &p), **parameters = arena(t, (count + 1) * sizeof(Type*));
            for (int i = 0; i < count; i++) { parameters[i] = read_signature_type(t, r->Context, &p); size += align8(size_of(parameters[i])); }
            parameters[count] = known[KnownIntPtr];
            int start = prepare_arguments(t, parameters, count + 1, header & 0x20), handle = error ? 0 : cb.Make(MakePointerSignature, returnType, size);
            EMIT(OP_CallPointer, start, data(t, handle))
            push_result(t, returnType);
            return 1;
        }
        case 0x28: call(t, next_method(t), 0); return 1;
        case 0x6F: call(t, next_method(t), 1); return 1;
        case 0x73: new_object(t, next_method(t)); return 1;
        case 0xC3: { Entry value = pop(t); int from = to_float(t, &value, R8), to = push(t, R8, null); EMIT(OP_CheckFinite, to, from) return 1; }
    }
    if (!convert(t, op)) fail(MakeUnsupported, t->method, op);
    return 1;
}

/* ---- Interface ---- */

int* translate_init(const Callbacks* callbacks, Type** types, int canInline) {
    cb = *callbacks;
    for (int i = 0; i < KnownCount; i++) known[i] = types[i];
    optimize = canInline;
    return &error;
}

static int* place(Translator* t, Type** types, int count, int* offset) {
    int* offsets = arena(t, count * sizeof(int));
    for (int i = 0; i < count; i++) { offsets[i] = *offset; *offset += align8(size_of(types[i])); }
    return offsets;
}

/* The caller frees what is in the result. Returns false if the method has no valid IL; then "Error" says why. */
int translate_method(Target* method, Result* result) {
    Body body;
    __builtin_memset(result, 0, sizeof(*result));
    error = 0;
    if (!meta_body(method->Context->Image, method->Rva, &body)) { fail(MakeInvalid, null, 0); result->Error = error; return 0; }
    Translator translator = { .method = method, .lastResult = -1, .lastStart = -1, .addStart = -1, .isLeaf = 1 }, *t = &translator;
    int isStatic = (method->Flags & MethodStatic) != 0, argCount = method->Count + !isStatic;
    t->r = (Reading){ .Method = method, .Context = method->Context, .ArgCount = argCount, .ClauseCount = body.RegionCount, .InlineArgs = -1, .Il = body.Il, .Length = (int)body.Length };

    /* The frame: arguments, locals, slots for exception handling, evaluation stack. */
    t->r.Args = arena(t, argCount * sizeof(Type*));
    if (!isStatic) t->r.Args[0] = is_value(method->Owner) ? by_ref(method->Owner) : method->Owner;
    for (int i = 0; i < method->Count; i++) t->r.Args[i + !isStatic] = method->Parameters[i];
    int offset = 0;
    t->r.ArgOffsets = place(t, t->r.Args, argCount, &offset);
    result->ArgsSize = result->ZeroStart = offset;
    t->r.LocalCount = read_locals(t, method->Context, &body, &t->r.Locals);
    t->r.LocalOffsets = place(t, t->r.Locals, t->r.LocalCount, &offset);
    if (body.RegionCount != 0) {
        t->regionSlot = offset;
        offset += 8;
        t->clauses = calloc(body.RegionCount, sizeof(Clause));
        for (int i = 0; i < body.RegionCount; i++) {
            Region region;
            meta_region(&body, i, &region);
            t->clauses[i] = (Clause){ .Kind = (int)region.Kind, .TryStart = (int)region.TryStart, .TryEnd = (int)(region.TryStart + region.TryLength), .HandlerStart = (int)region.HandlerStart,
                .HandlerEnd = (int)(region.HandlerStart + region.HandlerLength), .FilterStart = region.Kind == 1 ? (int)region.Token : -1,
                .CatchType = region.Kind == 0 ? resolve_type(method->Context, region.Token) : null, .Slot = offset };
            offset += 8;
        }
    }
    result->ZeroSize = offset - result->ZeroStart;
    int returnSize = align8(size_of(method->Return));
    /* Where the loop remembers the caller. The result is at the start of the frame, so this comes after it. */
    result->LinkOffset = max(offset, returnSize);
    t->stackBase = t->frameSize = result->LinkOffset + 24;
    if (!error) find_targets(t);
    if (!error) {
        t->codeAt = arena(t, (body.Length + 1) * sizeof(int));
        t->labels = arena(t, (body.Length + 1) * sizeof(Label*));
        t->ip = body.Il;
        int reachable = 1;
        while (t->ip < body.Il + body.Length) {
            const byte* start = t->ip;
            t->r.Offset = (int)(start - body.Il);
            reachable = start_instruction(t, reachable);
            t->codeAt[t->r.Offset] = t->codeCount;
            reachable = instruction(t, reachable);
            if (error) {
                /* Something that is not in the app or not supported. The code can still run if it does not get here. */
                int index = data(t, error);
                error = 0;
                EMIT(OP_Fail, index)
                t->constrained = null;
                reachable = 0;
                t->ip = start;
                skip(&t->ip);
            }
        }
        t->codeAt[body.Length] = t->codeCount;
        EMIT0(OP_Invalid)
        for (int i = 0; i < t->fixupCount; i++) t->code[t->fixups[i].At] = t->codeAt[t->fixups[i].IL];
        for (int i = 0; i < body.RegionCount; i++) {
            Clause* c = &t->clauses[i];
            c->Handler = t->codeAt[c->HandlerStart];
            c->StackSlot = t->stackBase;
            if (c->Kind == 1) c->Filter = t->codeAt[c->FilterStart];
        }
        result->ArgOffsets = malloc((argCount + 1) * sizeof(int));
        __builtin_memcpy(result->ArgOffsets, t->r.ArgOffsets, argCount * sizeof(int));
        result->ArgCount = argCount;
        result->Code = t->code; result->CodeSize = t->codeCount;
        result->Data = t->data; result->DataCount = t->dataCount;
        result->Clauses = t->clauses; result->ClauseCount = body.RegionCount;
        result->FrameSize = max(t->frameSize, returnSize) + 16;
        result->RegionSlot = t->regionSlot;
        result->IsLeaf = t->isLeaf;
    }
    else { free(t->code); free(t->data); free(t->clauses); }
    int ok = !error;
    result->Error = error;
    free(t->stack); free(t->fixups);
    for (Block* block = t->blocks; block != null;) { Block* next = block->Next; free(block); block = next; }
    return ok;
}
