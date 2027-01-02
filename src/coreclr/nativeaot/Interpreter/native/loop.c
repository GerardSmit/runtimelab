// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* The fast part of the interpreter loop in C. It runs in cooperative mode (SuppressGCTransition), so no GC can run
   while it has references in its variables. For that, it must not run for long while the GC waits: every jump and call
   looks at RhpTrapThreads. An instruction that has to throw, or that needs the slow path of the allocator or a cast, is
   left to C#, which starts it from the beginning. So nothing may be changed before the last "goto Leave". */
#include <stdint.h>
#include <stddef.h>

typedef struct NativeMethod { const int* Code; void** Data; int FrameSize, ZeroStart, ZeroSize, HasClauses, Id, LinkOffset, Entry; } NativeMethod;
typedef struct AllocContext { uint8_t* Ptr; uint8_t* Limit; } AllocContext;
typedef struct LoopState { const int* Ip; uint8_t* Fp; uint8_t* Limit; NativeMethod* Method; int Depth; AllocContext* Alloc; } LoopState;
typedef struct Link { const int* Ip; uint8_t* Fp; NativeMethod* Method; } Link;
/* What a virtual call runs for a type. Never changes once it is in the table. */
typedef struct VirtualTarget { void* MethodTable; intptr_t Key; NativeMethod* Target; void* Code; int Adjust, Call; } VirtualTarget;

static NativeMethod** interp_methods;
static VirtualTarget* volatile* interp_virtuals;
static void* interp_object;
void interp_init(NativeMethod** methods, VirtualTarget** virtuals, void* object) { interp_methods = methods; interp_virtuals = virtuals; interp_object = object; }

/* From the runtime. */
extern uint8_t* RhpGetThread(void);
extern void RhpAssignRef(void* to, void* value);
extern void RhpCheckedAssignRef(void* to, void* value);

#ifdef GC_TRAP
extern volatile uint32_t RhpTrapThreads;
#define TRAP if (__builtin_expect(RhpTrapThreads != 0, 0)) goto Leave;
#else
#define TRAP
#endif

static inline double ReadR8(const int* p) { double value; __builtin_memcpy(&value, p, 8); return value; }
static inline uint8_t* ReadPointer(const int* p) { uint8_t* value; __builtin_memcpy(&value, p, sizeof(value)); return value; }
/* A small result of compiled code: only its low bytes count. The numbers are those of "Kind". */
static inline void normalize(int kind, uint8_t* to) { switch (kind) {
    case 1: *(int32_t*)to = *(int8_t*)to; break; case 2: *(int32_t*)to = *to; break;
    case 3: *(int32_t*)to = *(int16_t*)to; break; case 4: *(int32_t*)to = *(uint16_t*)to; break; } }
/* A boxed value to its slot. */
static inline void load_value(int kind, int size, const uint8_t* from, uint8_t* to) {
    if (kind >= 1 && kind <= 4) { *(int32_t*)to = *(const int32_t*)from; normalize(kind, to); } /* Objects have room for 4 bytes. */
    else if (size == 4) *(int32_t*)to = *(const int32_t*)from; else if (size == 8) *(int64_t*)to = *(const int64_t*)from; else __builtin_memmove(to, from, size); }
#ifdef CALL_MANAGED
#include "direct.g.h"
extern void* RhpNewArrayFast(void* stack, void* type, intptr_t length);
/* No variable here has a reference while compiled code runs, since that can start a GC. It can also throw, and that
   leaves this function without running anything here. */
/* Shared generic code needs one more argument, after "this". Such an address has a tag and points to the code and
   the argument. The same rules as FunctionPointerOps.cs. */
#ifdef __wasm__
#define FAT_TAG ((intptr_t)1 << 31)
#else
#define FAT_TAG ((intptr_t)2)
#endif
static __attribute__((noinline)) int call_fat(void* stack, int info, intptr_t code, uint8_t* args) {
    void** fat = (void**)(code - FAT_TAG);
    int shape = info & 0xFF, count = shape % 6, first = info < 0 ? 1 : 0;
    if (shape >= 36 || count == 5) return 0;
    int64_t all[6];
    for (int i = 0; i < first; i++) all[i] = ((int64_t*)args)[i];
    *(void**)&all[first] = fat[1];
    for (int i = first; i < count; i++) all[i + 1] = ((int64_t*)args)[i];
    call_direct(stack, shape + 1, fat[0], (uint8_t*)all);
    *(int64_t*)args = all[0];
    return 1; }
#define CALL_HOST(info, code) { intptr_t address = (intptr_t)(code); if (address & FAT_TAG) { if (!call_fat(stack, info, address, args)) goto Leave; } \
    else call_direct(stack, (info) & 0xFF, (void*)address, args); } if ((info) & 0xFF00) normalize(((info) >> 8) & 0xFF, args);
#else
#define CALL_HOST(info, code) goto Leave;
#endif
#define KR8 ReadR8
#define KPTR ReadPointer
#define COPY(from, to, size, max) __builtin_memmove(to, from, size)
#define ZERO(to, size) __builtin_memset(to, 0, size)
#define SAT(name, from, to, min, max, high) static inline to name(from x) { return x != x ? 0 : x <= (from)(min) ? (min) : x >= (from)(high) ? (max) : (to)x; }
SAT(satR4I4, float, int32_t, INT32_MIN, INT32_MAX, 2147483648.0)
SAT(satR8I4, double, int32_t, INT32_MIN, INT32_MAX, 2147483648.0)
SAT(satR4U4, float, uint32_t, 0, UINT32_MAX, 4294967296.0)
SAT(satR8U4, double, uint32_t, 0, UINT32_MAX, 4294967296.0)
SAT(satR4I8, float, int64_t, INT64_MIN, INT64_MAX, 9223372036854775808.0)
SAT(satR8I8, double, int64_t, INT64_MIN, INT64_MAX, 9223372036854775808.0)
SAT(satR4U8, float, uint64_t, 0, UINT64_MAX, 18446744073709551616.0)
SAT(satR8U8, double, uint64_t, 0, UINT64_MAX, 18446744073709551616.0)

/* The type of the elements of an array: the field after the flags and the size. */
#define ELEMENT_TYPE(array) (*(void**)(*(uint8_t**)(array) + 8))
/* The allocation context follows one pointer at the start of the thread. */
#define ALLOC_CONTEXT (state->Alloc != NULL ? state->Alloc : (state->Alloc = (AllocContext*)(RhpGetThread() + sizeof(void*))))

/* Both end with "ip + 4", so calls have three operands. */
#define INVOKE(target, commit) uint8_t* callee = fp + ip[1]; const int* targetCode = target->Code; \
    if (targetCode == NULL || target->HasClauses || callee + target->FrameSize > state->Limit) goto Leave; \
    TRAP commit \
    Link* link = (Link*)(callee + target->LinkOffset); link->Ip = ip + 4; link->Fp = fp; link->Method = state->Method; state->Depth++; \
    for (uint8_t *zero = callee + target->ZeroStart, *end = zero + target->ZeroSize; zero < end; zero += 8) *(int64_t*)zero = 0; \
    state->Method = target; fp = callee; ip = code = targetCode;
#define CALL { NativeMethod* target = interp_methods[ip[3]]; INVOKE(target, ) } continue;
#define CALL_VIRTUAL { uint8_t* self = *(uint8_t**)(fp + ip[1]); if (self == NULL) goto Leave; \
    void* type = *(void**)self; \
    uint32_t hash = (uint32_t)((uintptr_t)type >> 3) * 0x9E3779B1u + (uint32_t)ip[3] * 0x85EBCA6Bu; \
    VirtualTarget* found = interp_virtuals[hash >> 20]; \
    if (found == NULL || found->MethodTable != type || found->Key != ip[3]) goto Leave; \
    if (found->Target == NULL) { uint8_t* args = fp + ip[1]; if (found->Call == 0) goto Leave; CALL_HOST(found->Call, found->Code) ip += 4; continue; } \
    INVOKE(found->Target, *(uint8_t**)callee = self + found->Adjust;) } continue;
#define RETURN { if (state->Depth == 0) return 0; state->Depth--; Link* link = (Link*)(fp + state->Method->LinkOffset); \
    ip = link->Ip; fp = link->Fp; state->Method = link->Method; code = state->Method->Code; continue; }
#ifdef CALL_MANAGED
#define NEW_ARRAY { void* type = KPTR(ip + 4); if (type == NULL) goto Leave; void* array = RhpNewArrayFast(stack, type, *(int32_t*)(fp + ip[3])); *(void**)(fp + ip[1]) = array; }
#else
#define NEW_ARRAY goto Leave;
#endif
/* Into a new object, which needs no write barrier. */
#define STORE_VALUE(size, from, to) switch (size) { case 1: *(to) = *(from); break; case 2: *(int16_t*)(to) = *(int16_t*)(from); break; case 4: *(int32_t*)(to) = *(int32_t*)(from); break; \
    case 8: *(int64_t*)(to) = *(int64_t*)(from); break; default: __builtin_memmove(to, from, size); }
#define null NULL
#define EXIT(x) return x
#define PROLOG const int* ip = state->Ip; uint8_t* fp = state->Fp; const int* code = state->Method->Code;
#define SAVE state->Ip = ip; state->Fp = fp; return -1;
#include "ops.g.h" /* The numbers. */
#define CASES

#if defined(__wasm__) || defined(ALL_LOOPS)
/* A switch. The best there is for WebAssembly. */
#define CASE(n) case OP_##n:
static int interp_switch(void* stack, LoopState* state) { PROLOG while (1) { switch (*ip) {
#include "ops.g.h"
    default: goto Leave; } Leave: SAVE } }
#undef CASE
#endif

#if !defined(__wasm__) || defined(ALL_LOOPS)
/* Computed goto: each instruction jumps to the next one itself. WebAssembly has no such jump. */
#define CASE(n) L_##n:
#define continue goto *labels[*ip]
#define LABEL(n) [OP_##n] = &&L_##n,
static int interp_goto(void* stack, LoopState* state) {
    static const void* const labels[OP_COUNT] = { [0 ... OP_COUNT - 1] = &&Leave, FAST_OPS(LABEL) };
    PROLOG continue;
#include "ops.g.h"
    Leave: SAVE }
#undef continue
#endif

/* Called like managed code, so they get the top of the shadow stack too. */
void* interp_entry(int mode) {
#ifdef ALL_LOOPS
    return mode == 1 ? (void*)interp_switch : (void*)interp_goto;
#elif defined(__wasm__)
    return (void*)interp_switch;
#else
    return (void*)interp_goto;
#endif
}
