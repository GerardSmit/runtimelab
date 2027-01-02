// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* The fast part of the interpreter loop in C. It runs in cooperative mode (SuppressGCTransition), so no GC can run
   while it has references in its variables. For that, it must not run for long while the GC waits: every jump and call
   looks at RhpTrapThreads. To throw, it sets "Error" and leaves the loop, and C# throws. An instruction that needs C#
   is left to it, which starts it from the beginning. So nothing may be changed before the last "goto Leave". */
#include <stdint.h>
#include <stddef.h>

typedef struct NativeMethod { const int* Code; void** Data; int FrameSize, ZeroStart, ZeroSize, HasClauses, Id, LinkOffset, Entry; const uint8_t* SmallArgs; const int* Shape; int StaticArgs, ArgsSize, ResultSize; struct HostCall** HostCalls; const struct EhClause* Clauses; int ClauseCount; } NativeMethod;
typedef struct AllocContext { uint8_t* Ptr; uint8_t* Limit; } AllocContext;
typedef struct LoopState { const int* Ip; uint8_t* Fp; uint8_t* Limit; NativeMethod* Method; int Depth; AllocContext* Alloc; int Error; } LoopState;
typedef struct Link { const int* Ip; uint8_t* Fp; NativeMethod* Method; } Link;
/* What a virtual call runs for a type. Never changes once it is in the table. */
typedef struct VirtualTarget { void* MethodTable; intptr_t Key; NativeMethod* Target; void* Code; int Adjust, Call; } VirtualTarget;

static NativeMethod** interp_methods;
static VirtualTarget* volatile* interp_virtuals;
static void* interp_object;
/* The type of the objects that delegates to interpreted methods pass, and where their fields are. */
typedef struct ClosureLayout { void* Type; int Native, Target, Adjust, PassTarget; } ClosureLayout;
static ClosureLayout interp_closure;
void interp_init(NativeMethod** methods, VirtualTarget** virtuals, void* object, const ClosureLayout* closure) {
    interp_methods = methods; interp_virtuals = virtuals; interp_object = object; interp_closure = *closure; }

/* From the runtime. */
extern uint8_t* RhpGetThread(void);
extern void RhpAssignRef(void* to, void* value);
extern void RhpCheckedAssignRef(void* to, void* value);

#ifdef GC_TRAP
extern volatile uint32_t RhpTrapThreads;
extern void RhpGcPoll(void* stack);
#define TRAP if (__builtin_expect(RhpTrapThreads != 0, 0)) goto Poll;
#else
#define TRAP
#endif

static inline double ReadR8(const int* p) { double value; __builtin_memcpy(&value, p, 8); return value; }
static inline uint8_t* ReadPointer(const int* p) { uint8_t* value; __builtin_memcpy(&value, p, sizeof(value)); return value; }
/* A small result of compiled code: only its low bytes count. The numbers are those of "Kind". */
static inline void normalize(int kind, uint8_t* to) { switch (kind) {
    case 1: *(int32_t*)to = *(int8_t*)to; break; case 2: *(int32_t*)to = *to; break;
    case 3: *(int32_t*)to = *(int16_t*)to; break; case 4: *(int32_t*)to = *(uint16_t*)to; break; } }
/* Most structs are small, and then this is faster than a call (on WebAssembly, "memory.copy" is one too). It reads
   everything before it writes, as the two can overlap. The vectors are SIMD where the target has that, and else two
   words. The last word or vector can have a part of the one before it. */
typedef uint64_t Vector16 __attribute__((vector_size(16), aligned(1)));
typedef uint64_t Word __attribute__((aligned(1)));
static __attribute__((noinline)) void copy_other(uint8_t* to, const uint8_t* from, uint32_t size) { __builtin_memmove(to, from, size); }
static inline __attribute__((always_inline)) void copy_struct(uint8_t* to, const uint8_t* from, uint32_t size) {
    if (__builtin_expect(size > 64 || size < 8, 0)) { copy_other(to, from, size); return; }
    if (size <= 16) { uint64_t a = *(const Word*)from, b = *(const Word*)(from + size - 8); *(Word*)to = a; *(Word*)(to + size - 8) = b; return; }
    Vector16 a = *(const Vector16*)from, d = *(const Vector16*)(from + size - 16);
    if (size > 32) {
        Vector16 b = *(const Vector16*)(from + 16), c = *(const Vector16*)(from + size - 32);
        *(Vector16*)(to + 16) = b; *(Vector16*)(to + size - 32) = c; }
    *(Vector16*)to = a; *(Vector16*)(to + size - 16) = d; }
/* A boxed value to its slot. */
static inline void load_value(int kind, int size, const uint8_t* from, uint8_t* to) {
    if (kind >= 1 && kind <= 4) { *(int32_t*)to = *(const int32_t*)from; normalize(kind, to); } /* Objects have room for 4 bytes. */
    else if (size == 4) *(int32_t*)to = *(const int32_t*)from; else if (size == 8) *(int64_t*)to = *(const int64_t*)from; else copy_struct(to, from, size); }
/* The instruction at "Ip" throws. The numbers are those of "ThrowError". */
#define FAIL(n) { state->Error = (n); goto Leave; }

/* The type of the elements of an array: the field after the flags and the size. */
#define ELEMENT_TYPE(array) (*(void**)(*(uint8_t**)(array) + 8))
/* The flags at the start of a method table. */
#define TYPE_FLAGS(type) (*(const uint32_t*)(type))
enum { HasFinalizer = 0x00100000, RequiresAlign8 = 0x1000, ElementClass = 0x14, KIND_REF = 13, CCTOR_DONE = 64 };
#define HAS_COMPONENTS(object) ((int32_t)TYPE_FLAGS(*(void**)(object)) < 0) /* An array or a string. */

#define ELEMENT_KIND(type) ((TYPE_FLAGS(type) >> 26) & 0x1F)
static inline int same_primitive(const void* a, const void* b) { uint32_t kind = ELEMENT_KIND(a); return kind == ELEMENT_KIND(b) && kind >= 2 && kind <= 15; }

/* Managed code of the runtime that does not throw, so it can be called on all targets. It can start a GC. */
extern uint8_t RhTypeCast_AreTypesAssignable(void* stack, void* from, void* to);
static __attribute__((noinline)) int is_assignable(void* stack, const uint8_t* object, void* type) {
    return RhTypeCast_AreTypesAssignable(stack, *(void* const*)object, type); }
extern void RhBulkMoveWithWriteBarrier(void* stack, void* to, const void* from, size_t size);
/* A struct with references has a size that is a multiple of that of a pointer. */
static __attribute__((noinline)) void copy_barrier(void* stack, void* to, const void* from, uint32_t size) {
    if (size % sizeof(void*) != 0) __builtin_memmove(to, from, size); else RhBulkMoveWithWriteBarrier(stack, to, from, size); }
/* The type may be null if the loop cannot handle it. An object that does not fit is left to C# if it is an array or a
   string, which can have interfaces that the runtime does not know. "p" is read again, as the call can start a GC. */
#define CAST(otherwise) { uint8_t* p = *(uint8_t**)(fp + ip[2]); void* type = KPTR(ip + 4); \
    if (p != NULL && *(void**)p != type) { if (type == NULL) goto Leave; SLOW int fits = is_assignable(stack, p, type); p = *(uint8_t**)(fp + ip[2]); \
        if (!fits) { if (HAS_COMPONENTS(p)) goto Leave; otherwise } } \
    *(uint8_t**)(fp + ip[1]) = p; }

/* The elements of an array start at its base size, less the header before the object. */
static __attribute__((noinline)) void init_array(uint8_t* array, const void* data) {
    const uint8_t* type = *(const uint8_t**)array;
    __builtin_memcpy(array + *(const uint32_t*)(type + 4) - sizeof(void*), data, (size_t)(TYPE_FLAGS(type) & 0xFFFF) * *(const uint32_t*)(array + sizeof(void*))); }
/* Get, Set and Address of a multi-dimensional array: the lengths and then the lower bounds follow the total length.
   Returns an error, or -1 for the constructor, which is left to C#. */
static __attribute__((noinline)) int array_call(void* stack, const int* ip, uint8_t* fp) {
    int rank = ip[3], what = ip[4] & 0xFF, kind = ip[4] >> 8, size = ip[5];
    if (what == 3) return -1;
    uint8_t* args = fp + ip[1];
    uint8_t* array = *(uint8_t**)args;
    if (array == NULL) return 1;
    const int32_t* lengths = (const int32_t*)(array + 2 * sizeof(void*));
    size_t index = 0;
    for (int i = 0; i < rank; i++) {
        uint32_t current = (uint32_t)*(int32_t*)(args + 8 + i * 8) - (uint32_t)lengths[rank + i];
        if (current >= (uint32_t)lengths[i]) return 2;
        index = index * (uint32_t)lengths[i] + current; }
    uint8_t* element = array + 2 * sizeof(void*) + 8 * rank + index * (size_t)size;
    uint8_t* value = args + 8 + rank * 8;
    if (what == 2) *(uint8_t**)args = element;
    else if (what == 0) switch (kind) {
        case 1: *(int32_t*)args = *(int8_t*)element; break; case 2: *(int32_t*)args = *element; break;
        case 3: *(int32_t*)args = *(int16_t*)element; break; case 4: *(int32_t*)args = *(uint16_t*)element; break;
        default: __builtin_memmove(args, element, size); }
    else if (kind == KIND_REF) RhpCheckedAssignRef(element, *(void**)value);
    else if (kind == 15) copy_barrier(stack, element, value, size);
    else __builtin_memmove(element, value, size);
    return 0; }
/* The checked conversions. "what" is the source kind and the target kind. Returns false on overflow. */
static __attribute__((noinline)) int convert_checked(uint8_t* to, const uint8_t* from, int what) {
    int source = what & 0xFF, target = what >> 8;
    /* I1, U1, I2, U2, I4, U4, I8, U8 */
    static const int64_t lowest[] = { INT8_MIN, 0, INT16_MIN, 0, INT32_MIN, 0, INT64_MIN, 0 };
    static const uint64_t highest[] = { INT8_MAX, UINT8_MAX, INT16_MAX, UINT16_MAX, INT32_MAX, UINT32_MAX, INT64_MAX, UINT64_MAX };
    uint64_t min = (uint64_t)lowest[target - 1], max = highest[target - 1], result;
    if (source == 11 || source == 12) {
        double value = source == 11 ? *(const float*)from : *(const double*)from;
        double low = (double)lowest[target - 1], high = (double)(max / 2 + 1) * 2; /* One more than the highest. */
        /* The limits of 64 bits are not exact as doubles, but no double is between them and the next integer. */
        if (!((target == 7 ? value >= low : value > low - 1) && value < high)) return 0;
        result = target == 8 ? (uint64_t)value : (uint64_t)(int64_t)value; }
    else {
        result = source == 5 ? (uint64_t)(int64_t)*(const int32_t*)from : source == 6 ? *(const uint32_t*)from : *(const uint64_t*)from;
        if ((source == 5 || source == 7) && (int64_t)result < 0) { if ((int64_t)result < (int64_t)min) return 0; }
        else if (result > max) return 0; }
    if (target >= 7) *(uint64_t*)to = result; else *(uint32_t*)to = (uint32_t)result;
    return 1; }

#include "direct.g.h"
extern void* RhpNewFast(void* stack, void* type);
extern void* RhpNewFinalizable(void* stack, void* type);
#ifdef __wasm__
extern void* RhpNewFastAlign8(void* stack, void* type);
extern void* RhpNewFastMisalign(void* stack, void* type);
extern void* RhpNewFinalizableAlign8(void* stack, void* type);
extern void* RhpNewArrayFastAlign8(void* stack, void* type, intptr_t length);
#endif
extern void* RhpNewArrayFast(void* stack, void* type, intptr_t length);
/* When the allocation context has no room, or the type needs more than a plain allocation. */
static __attribute__((noinline)) uint8_t* new_object(void* stack, void* type) {
    uint32_t flags = TYPE_FLAGS(type);
#ifdef __wasm__
    if (flags & RequiresAlign8)
        return flags & HasFinalizer ? RhpNewFinalizableAlign8(stack, type)
            : ((flags >> 26) & 0x1F) < ElementClass ? RhpNewFastMisalign(stack, type) : RhpNewFastAlign8(stack, type);
#endif
    return flags & HasFinalizer ? RhpNewFinalizable(stack, type) : RhpNewFast(stack, type); }
/* Goes after each call of managed code. With emulated exception handling, code that throws returns, with this flag set.
   The C function then returns at once, as compiled code does, and its caller sees the flag. The loop returns 0, which
   means that it is done. */
#ifdef EMULATED_EH
extern __attribute__((address_space(1))) int RhpExceptionThrown; /* A WebAssembly global. */
#define CHECK_THROWN if (__builtin_expect(RhpExceptionThrown != 0, 0)) return 0;
#else
#define CHECK_THROWN
#endif
/* No variable here has a reference while compiled code runs, since that can start a GC. It can also throw, and that
   leaves the functions here without running anything more, see "CHECK_THROWN". */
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
#define CALL_HOST(info, code) { intptr_t address = (intptr_t)(code); if (address & FAT_TAG) { SLOW if (!call_fat(stack, info, address, args)) { CALL_THUNK((void*)address) } } \
    else call_direct(stack, (info) & 0xFF, (void*)address, args); CHECK_THROWN } if ((info) & 0xFF00) normalize(((info) >> 8) & 0xFF, args);
#define KR8 ReadR8
#define KPTR ReadPointer
#define COPY(from, to, size, max) copy_struct(to, from, size)
static __attribute__((noinline)) void zero_other(uint8_t* to, uint32_t size) { __builtin_memset(to, 0, size); }
static inline __attribute__((always_inline)) void zero_struct(uint8_t* to, uint32_t size) {
    if (__builtin_expect(size > 64 || size < 8, 0)) { zero_other(to, size); return; }
    if (size >= 16) {
        Vector16 zero = { 0, 0 };
        for (uint8_t *at = to, *last = to + size - 16; at < last; at += 16) *(Vector16*)at = zero;
        *(Vector16*)(to + size - 16) = zero; return; }
    *(Word*)to = 0; *(Word*)(to + size - 8) = 0; }
#define ZERO(to, size) zero_struct(to, size)
#define SAT(name, from, to, min, max, high) static inline to name(from x) { return x != x ? 0 : x <= (from)(min) ? (min) : x >= (from)(high) ? (max) : (to)x; }
SAT(satR4I4, float, int32_t, INT32_MIN, INT32_MAX, 2147483648.0)
SAT(satR8I4, double, int32_t, INT32_MIN, INT32_MAX, 2147483648.0)
SAT(satR4U4, float, uint32_t, 0, UINT32_MAX, 4294967296.0)
SAT(satR8U4, double, uint32_t, 0, UINT32_MAX, 4294967296.0)
SAT(satR4I8, float, int64_t, INT64_MIN, INT64_MAX, 9223372036854775808.0)
SAT(satR8I8, double, int64_t, INT64_MIN, INT64_MAX, 9223372036854775808.0)
SAT(satR4U8, float, uint64_t, 0, UINT64_MAX, 18446744073709551616.0)
SAT(satR8U8, double, uint64_t, 0, UINT64_MAX, 18446744073709551616.0)

/* The allocation context follows one pointer at the start of the thread. */
/* "interp_rare" sets it. */
#define ALLOC_CONTEXT state->Alloc; if (context == NULL) goto Leave

static void run_other(void* stack, LoopState* state, NativeMethod* method, uint8_t* args);
#include "calls.h"
/* "length": that of the instruction. */
#define INVOKE(target, commit, length) uint8_t* callee = fp + ip[1]; const int* targetCode = __atomic_load_n(&target->Code, __ATOMIC_ACQUIRE); \
    if (targetCode == NULL) { SLOW PREPARE(target) CHECK_THROWN targetCode = __atomic_load_n(&target->Code, __ATOMIC_ACQUIRE); } \
    if (__builtin_expect(target->HasClauses | (callee + target->FrameSize > state->Limit), 0)) { SLOW \
        commit run_other(stack, state, target, callee); CHECK_THROWN ip += length; continue; } \
    commit \
    Link* link = (Link*)(callee + target->LinkOffset); link->Ip = ip + length; link->Fp = fp; link->Method = state->Method; state->Depth++; \
    for (uint8_t *zero = callee + target->ZeroStart, *end = zero + target->ZeroSize; zero < end; zero += 8) *(int64_t*)zero = 0; \
    state->Method = target; fp = callee; ip = code = targetCode; TRAP
#define CALL { NativeMethod* target = interp_methods[ip[3]]; INVOKE(target, , 4) } continue;
#define FIND_VIRTUAL(type, key) interp_virtuals[((uint32_t)((uintptr_t)(type) >> 3) * 0x9E3779B1u + (uint32_t)(key) * 0x85EBCA6Bu) >> 20]
#define MATCHES(found, type, key) ((found) != NULL && (found)->MethodTable == (type) && (found)->Key == (key))
#define CALL_VIRTUAL { uint8_t* self = *(uint8_t**)(fp + ip[1]); if (self == NULL) FAIL(1) \
    void* type = *(void**)self; \
    VirtualTarget* found = FIND_VIRTUAL(type, ip[3]); \
    if (!MATCHES(found, type, ip[3])) { SLOW RESOLVE CHECK_THROWN found = FIND_VIRTUAL(type, ip[3]); if (!MATCHES(found, type, ip[3])) goto Leave; } \
    if (found->Target == NULL) { uint8_t* args = fp + ip[1]; if (found->Call == 0) { SLOW CALL_THUNK(found->Code) } else { CALL_HOST(found->Call, found->Code) } ip += 4; continue; } \
    INVOKE(found->Target, *(uint8_t**)callee = self + found->Adjust;, 4) } continue;
#define RETURN { if (state->Depth == 0) return 0; state->Depth--; Link* link = (Link*)(fp + state->Method->LinkOffset); \
    ip = link->Ip; fp = link->Fp; state->Method = link->Method; code = state->Method->Code; continue; }
/* On 32 bits, the high half of the type says that the elements have to be aligned to 8 bytes. */
#ifdef __wasm__
#define NEW_ARRAY_OF(type, length) (ip[5] ? RhpNewArrayFastAlign8(stack, type, length) : RhpNewArrayFast(stack, type, length))
#else
#define NEW_ARRAY_OF(type, length) RhpNewArrayFast(stack, type, length)
#endif
#define NEW_ARRAY { void* type = KPTR(ip + 4); void* array = NEW_ARRAY_OF(type, *(int32_t*)(fp + ip[3])); CHECK_THROWN *(void**)(fp + ip[1]) = array; }
#define NEW_OBJECT { void* type = KPTR(ip + 3); void* object = new_object(stack, type); CHECK_THROWN *(void**)(fp + ip[1]) = object; }
/* The value is read from the frame after the allocation, which can start a GC, and the result may replace it. */
#define NEW_BOX(from) { void* type = KPTR(ip + 4); if (type == NULL) goto Leave; uint8_t* object = new_object(stack, type); CHECK_THROWN \
    copy_barrier(stack, object + sizeof(void*), fp + (from), ip[7]); *(uint8_t**)(fp + ip[1]) = object; }
/* A byte array that the frame keeps alive and in place, as the GC scans frames conservatively. */
#define LOC_ALLOC { void* type = KPTR(ip + 3); int length = *(int32_t*)(fp + ip[2]); \
    uint8_t* array = RhpNewArrayFast(stack, type, length < 1 ? 1 : length); CHECK_THROWN *(uint8_t**)(fp + ip[1]) = array + 2 * sizeof(void*); }
/* Into a new object, which needs no write barrier. */
#define STORE_VALUE(size, from, to) switch (size) { case 1: *(to) = *(from); break; case 2: *(int16_t*)(to) = *(int16_t*)(from); break; case 4: *(int32_t*)(to) = *(int32_t*)(from); break; \
    case 8: *(int64_t*)(to) = *(int64_t*)(from); break; default: copy_struct(to, from, size); }
#define null NULL
#define EXIT(x) return x
#define PROLOG const int* ip = state->Ip; uint8_t* fp = state->Fp; const int* code = state->Method->Code;
#define SAVE state->Ip = ip; state->Fp = fp; return -1;
#include "ops.g.h" /* The numbers. */

/* One instruction that needs more than the loop itself does: most of these call something. Returns 1 to go on with the loop, 0 if
   an exception is on its way (see "CHECK_THROWN"), and -1 if C# has to do it. */
#define RARE_CASES
#define SLOW
#define CASE(n) case OP_##n:
static __attribute__((noinline)) int interp_rare(void* stack, LoopState* state) {
    PROLOG
    if (state->Alloc == NULL) state->Alloc = (AllocContext*)(RhpGetThread() + sizeof(void*));
    for (int isDone = 0;; isDone = 1) {
        if (isDone) { Poll: __attribute__((unused)); state->Ip = ip; state->Fp = fp; return 1; }
        switch (*ip) {
#include "ops.g.h"
            default: goto Leave; } }
    Leave: SAVE }
#undef RARE_CASES
#undef SLOW
#define SLOW goto Leave;
#define HOT_CASES
#ifdef GC_TRAP
#define POLL Poll: state->Ip = ip; state->Fp = fp; return -2;
#define DO_POLL if (result == -2) { RhpGcPoll(stack); continue; }
#else
#define POLL
#define DO_POLL
#endif
/* "loop" returns -1 for an instruction that it does not do, and -2 to let the GC run. */
#define RUN_LOOP(loop) while (1) { int result = loop(stack, state); DO_POLL if (result != -1) return result; \
    if (state->Error != 0) return -1; result = interp_rare(stack, state); if (result != 1) return result; }

#if defined(__wasm__) || defined(ALL_LOOPS)
/* A switch. The best there is for WebAssembly: functions that end with a tail call of the next one are 2 to 3 times
   slower there, because the engine checks each indirect call. */
static __attribute__((noinline)) int loop_switch(void* stack, LoopState* state) { PROLOG while (1) { switch (*ip) {
#include "ops.g.h"
    default: goto Leave; } Leave: SAVE POLL } }
static int interp_switch(void* stack, LoopState* state) { RUN_LOOP(loop_switch) }
#endif
#undef CASE

#if !defined(__wasm__) || defined(ALL_LOOPS)
/* Computed goto: each instruction jumps to the next one itself. WebAssembly has no such jump. */
#define CASE(n) L_##n:
#define continue goto *labels[*ip]
#define LABEL(n) [OP_##n] = &&L_##n,
static __attribute__((noinline)) int loop_goto(void* stack, LoopState* state) {
    static const void* const labels[OP_COUNT] = { [0 ... OP_COUNT - 1] = &&Leave, FAST_OPS(LABEL) };
    PROLOG continue;
#include "ops.g.h"
    Leave: SAVE POLL }
#undef continue
static int interp_goto(void* stack, LoopState* state) { RUN_LOOP(loop_goto) }
#endif

/* Called by the stubs, like managed code, with "this" and their arguments in 8-byte slots. Runs the method and
   puts the result in the first slot. Returns false if C# has to do it. The frames are at the top of the shadow stack, which
   the GC scans up to where the code that is called has its own. "interp_resume" goes on in C# when the loop leaves
   something to it. */
static int (*interp_resume)(void* stack, LoopState* state);
/* Runs a method with exception handlers or with a frame that is too large for C. It gets a "LoopState" for "Fp" and "Limit". */
static void (*interp_run)(void* stack, LoopState* state);
#ifdef ALL_LOOPS
static int interp_mode;
#define RUN (interp_mode == 1 ? interp_switch(stack, &state) : interp_goto(stack, &state))
#elif defined(__wasm__)
#define RUN interp_switch(stack, &state)
#else
#define RUN interp_goto(stack, &state)
#endif
enum { HasThis = 2, Plain = 8, FrameWords = 256 };
/* The runtime walks the shadow stack for exceptions and the GC, and for that each frame has the address of its
   description in its last word. So the frames here look like those of the C# method "Interpreter.MeasureFrame", which
   has only an array of references: as large, with the same words after that array. */
static struct { int Offset, Size, Tail; void* Words[16]; } interp_frame;
static uint8_t* measured_frame;
static uint8_t* align_frame(void* stack) {
    if ((uintptr_t)stack & 7) { *(void**)stack = NULL; return (uint8_t*)stack + sizeof(void*); } /* A zero is padding. */
    return stack; }
static void interp_measured(void* stack, uint8_t* array) {
    uint8_t* end = array + FrameWords * sizeof(void*);
    interp_frame.Offset = (int)(array - measured_frame);
    interp_frame.Size = (int)((uint8_t*)stack - measured_frame);
    interp_frame.Tail = (int)(((uint8_t*)stack - end) / sizeof(void*));
    if (interp_frame.Tail > 16) __builtin_trap();
    __builtin_memcpy(interp_frame.Words, end, interp_frame.Tail * sizeof(void*)); }
static void interp_measure(void* stack, void (*measure)(void*)) { measured_frame = align_frame(stack); measure(measured_frame); }
void interp_frame_functions(void** functions) { functions[0] = (void*)interp_measure; functions[1] = (void*)interp_measured; }
/* Makes a frame at the top of the shadow stack. Sets "limit", and "stack" to the new top. */
#define NEW_FRAME uint8_t* frame = align_frame(stack); stack = frame + interp_frame.Size; \
    uint8_t *limit = frame + interp_frame.Offset + FrameWords * sizeof(void*), *fp = (uint8_t*)(((uintptr_t)(frame + interp_frame.Offset) + 7) & ~(uintptr_t)7); \
    for (int i = 0; i < interp_frame.Tail; i++) ((void**)limit)[i] = interp_frame.Words[i];
#define FITS_FRAME(method) ((method)->FrameSize <= (FrameWords - 1) * (int)sizeof(void*))

static int chunk_fits(void* stack, NativeMethod* method) {
    return FITS_FRAME(method) && (RhpHasSufficientExecutionStack((uint8_t*)stack + 8 + interp_frame.Size) & 0xFF); }
/* Runs a method with its arguments at "fp", where the result goes too. */
static void run_method(void* stack, AllocContext* alloc, NativeMethod* method, uint8_t* fp, uint8_t* limit) {
    LoopState state = { method->Code, fp, limit, method, 0, alloc };
    if (method->HasClauses || fp + method->FrameSize > limit) { interp_run(stack, &state); return; }
    for (uint8_t *zero = fp + method->ZeroStart, *end = zero + method->ZeroSize; zero < end; zero += 8) *(int64_t*)zero = 0;
    if (*state.Ip >= OP_FirstSlow || RUN < 0) interp_resume(stack, &state); }
/* For a frame that does not fit: new memory at the top of the shadow stack, and a loop of its own, since this one
   has nothing of its own above it. */
static void run_chunk(void* stack, AllocContext* alloc, NativeMethod* method, uint8_t* args) {
    if (!chunk_fits(stack, method)) { run_method(stack, alloc, method, args, args); return; } /* C# makes the memory, or throws. */
    NEW_FRAME
    __builtin_memmove(fp, args, method->ArgsSize);
    run_method(stack, alloc, method, fp, limit);
    __builtin_memmove(args, fp, (method->ResultSize + 7) & ~7); }
static __attribute__((noinline)) void run_other(void* stack, LoopState* state, NativeMethod* method, uint8_t* args) {
    if (args + method->FrameSize > state->Limit) run_chunk(stack, state->Alloc, method, args);
    else run_method(stack, state->Alloc, method, args, state->Limit); }
/* Calls on a box of the value at the address in "args": compiled shared code that needs "this" boxed, and "constrained." calls
   of a method that the type does not have itself. "target" is the interpreted method to run, or null for the compiled one.
   The box and the address of the value are in a frame of their own, where the GC looks and which the result does not
   overwrite. "copy": the value gets the changes of the box. Returns 0, having done nothing, if C# has to do it. */
static __attribute__((noinline)) int call_boxed(void* stack, AllocContext* alloc, const HostCall* call, uint8_t* args, void* code,
        NativeMethod* target, int adjust, void* type, int size, int copy) {
    if (*(void**)args == NULL) return 0;
    if (target != NULL) {
        if (__atomic_load_n(&target->Code, __ATOMIC_ACQUIRE) == NULL) { interp_prepare(stack, target->Id); CHECK_THROWN }
    }
    else if (call == NULL || call->Count > 32) return 0;
    NEW_FRAME
    (void)limit;
    void** slots = (void**)fp;
    slots[0] = NULL;
    slots[1] = *(void**)args;
    uint8_t* box = new_object(stack, type);
    CHECK_THROWN
    slots[0] = box;
    copy_barrier(stack, box + sizeof(void*), slots[1], size);
    if (target != NULL) {
        *(uint8_t**)args = (uint8_t*)slots[0] + adjust;
        run_chunk(stack, alloc, target, args);
        CHECK_THROWN
    } else {
        void* pointers[33];
        host_pointers(call, args + 8, pointers);
        void* returned = ((void* (*)(void*, void*, void*, void*, void**))call->Thunk)(stack, code, slots, args, pointers);
        CHECK_THROWN
        if (call->Flags & CallReturnsReference) *(void**)args = returned;
        else normalize(call->Result, args);
    }
    if (copy) copy_barrier(stack, slots[1], (uint8_t*)slots[0] + sizeof(void*), size);
    return 1; }

/* A delegate type of a loaded assembly has no compiled "Invoke", so the loop calls its targets one after the other. Each
   of them is a closure. */
static NativeMethod* delegate_method(const uint8_t* delegate) {
    const uint8_t* closure = *(uint8_t* const*)(delegate + interp_delegate_target);
    return *(NativeMethod* const*)(closure + interp_closure.Native); }
/* Whether the loop can call this target. It changes nothing, as that cannot be left to C# after the first one. */
static int can_invoke(void* stack, uint8_t* const* slot) {
    const uint8_t* closure = *(uint8_t* const*)(*slot + interp_delegate_target);
    if (closure == NULL || *(void* const*)closure != interp_closure.Type) return 0;
    NativeMethod* method = delegate_method(*slot);
    if (method == NULL) {
        closure = *(uint8_t* const*)(*slot + interp_delegate_target);
        const HostCall* call = *(const HostCall* const*)(closure + interp_closure_call);
        return call != NULL && call->Count <= 32 && !(call->Flags & (CallBoxes | CallNullable))
            && ((call->Flags & CallStatic) || *(void* const*)(closure + interp_closure.Target) != NULL); }
    if (__atomic_load_n(&method->Code, __ATOMIC_ACQUIRE) == NULL) { interp_prepare(stack, method->Id); CHECK_THROWN }
    return 1; }
/* "args" starts with the delegate, and gets the result. */
static void invoke_closure(void* stack, AllocContext* alloc, uint8_t* args) {
    NativeMethod* method = delegate_method(*(uint8_t**)args);
    const uint8_t* closure = *(uint8_t* const*)(*(uint8_t**)args + interp_delegate_target);
    if (method == NULL) { call_bound(stack, args, closure); return; }
    if (*(closure + interp_closure.PassTarget) || method->StaticArgs < 0)
        *(uint8_t**)args = *(uint8_t* const*)(closure + interp_closure.Target) + *(const intptr_t*)(closure + interp_closure.Adjust);
    else __builtin_memmove(args, args + 8, method->StaticArgs);
    run_chunk(stack, alloc, method, args); }
/* The frame has the array of the targets and a copy of the arguments for one call. */
static __attribute__((noinline)) int call_multicast(void* stack, AllocContext* alloc, uint8_t* args, int argsSize, int resultSize) {
    uint8_t* delegate = *(uint8_t**)args;
    if (*(uint8_t**)(delegate + interp_delegate_target) != delegate || argsSize > 512) return 0;
    int count = (int)*(intptr_t*)(delegate + interp_delegate_count);
    NEW_FRAME
    (void)limit;
    uint8_t** slots = (uint8_t**)fp;
    uint8_t* work = fp + 8;
    slots[0] = *(uint8_t**)(*(uint8_t**)args + interp_delegate_helper);
    /* Each element of the array is a struct with the delegate. */
    #define TARGET(i) (*(uint8_t**)(slots[0] + (2 + (i)) * sizeof(void*)))
    for (int i = 0; i < count; i++) {
        *(uint8_t**)work = TARGET(i);
        int fits = can_invoke(stack, (uint8_t**)work);
        CHECK_THROWN
        if (!fits) return 0; }
    for (int i = 0; i < count; i++) {
        __builtin_memmove(work, args, argsSize);
        *(uint8_t**)work = TARGET(i);
        invoke_closure(stack, alloc, work);
        CHECK_THROWN }
    #undef TARGET
    __builtin_memmove(args, work, resultSize);
    return 1; }

/* "Clause" of "translate.h". C# fills "CatchTable" before the first search. */
typedef struct EhClause { int Kind, TryStart, TryEnd, Other[7]; void *CatchType, *CatchTable; } EhClause;
enum { ClauseCatch = 0, ClauseFilter = 1, ClauseFinally = 2, ClauseFault = 4 };
/* The next clause from "from" that covers the try block of "region", which is the index of the innermost one plus one,
   and lies in the scope. With an exception: one that catches it or has a filter. Without: a finally or fault block.
   Returns -1 if there is none. */
static int next_clause(void* stack, const NativeMethod* method, int region, int from, int scopeStart, int scopeEnd, void* const* exception) {
    /* The method table of the exception: the object itself is not needed, and C# holds it. */
    void* type = exception != NULL ? *(void**)*exception : NULL;
    const EhClause* current = &method->Clauses[region - 1];
    for (int i = from; i < method->ClauseCount; i++) {
        const EhClause* clause = &method->Clauses[i];
        if (clause->TryStart < scopeStart || clause->TryEnd > scopeEnd || clause->TryStart > current->TryStart || clause->TryEnd < current->TryEnd)
            continue;
        if (type == NULL) { if (clause->Kind == ClauseFinally || clause->Kind == ClauseFault) return i; }
        else if (clause->Kind == ClauseFilter) return i;
        else if (clause->Kind == ClauseCatch && (type == clause->CatchTable || RhTypeCast_AreTypesAssignable(stack, type, clause->CatchTable))) return i; }
    return -1; }
void interp_clause_functions(void** functions) { functions[0] = (void*)next_clause; }
static int interp_enter(void* stack, uint8_t* self, intptr_t stub, int64_t* args, int count) {
    NativeMethod* method;
    intptr_t adjust;
    void* type = *(void**)self;
    int passTarget = 0;
    if (type == interp_closure.Type) {
        method = *(NativeMethod**)(self + interp_closure.Native);
        if (__atomic_load_n(&method->Entry, __ATOMIC_ACQUIRE) == 0) { interp_prepare(stack, method->Id); CHECK_THROWN self = *(uint8_t**)args; }
        adjust = *(intptr_t*)(self + interp_closure.Adjust);
        passTarget = *(self + interp_closure.PassTarget);
        self = *(uint8_t**)(self + interp_closure.Target);
    } else {
        intptr_t key = -stub - 1;
        VirtualTarget* found = FIND_VIRTUAL(type, key);
        /* Another thread can put something else in the same place. */
        while (!MATCHES(found, type, key)) { interp_resolve_stub(stack, args, stub); CHECK_THROWN found = FIND_VIRTUAL(type, key); }
        method = found->Target;
        adjust = found->Adjust;
        if (__atomic_load_n(&method->Entry, __ATOMIC_ACQUIRE) == 0) { interp_prepare(stack, method->Id); CHECK_THROWN }
        self = *(uint8_t**)args;
    }
    int entry = __atomic_load_n(&method->Entry, __ATOMIC_ACQUIRE); /* C# sets it last. */
    const int* shape = entry & Plain ? NULL : method->Shape;
    if (method->ArgsSize > (FrameWords - 1) * (int)sizeof(void*) || method->ResultSize > (FrameWords - 1) * (int)sizeof(void*)) return 0;
    NEW_FRAME
    uint8_t* to = fp;
    uint8_t* result = NULL;
    if (passTarget || (entry & HasThis)) { *(uint8_t**)fp = self + adjust; to += 8; }
    if (shape != NULL) result = load_args(shape, passTarget, args + 1, to);
    else for (int i = 0; i < count; i++) ((int64_t*)to)[i] = args[i + 1];
    /* Only the low bytes of a small integer count. */
    if (method->SmallArgs != NULL) for (const uint8_t* arg = method->SmallArgs; arg[0] != 0; arg += 2) normalize(arg[0], fp + 8 * arg[1]);
    run_method(stack, NULL, method, fp, limit);
    CHECK_THROWN
    if (shape != NULL) store_result(shape, result, fp, args);
    else args[0] = *(int64_t*)fp;
    return 1; }
void* interp_entry_point(void* resume, void* run) {
    interp_resume = (int (*)(void*, LoopState*))resume; interp_run = (void (*)(void*, LoopState*))run; return (void*)interp_enter; }

/* Called like managed code, so they get the top of the shadow stack too. */
void* interp_entry(int mode) {
#ifdef ALL_LOOPS
    interp_mode = mode;
    return mode == 1 ? (void*)interp_switch : (void*)interp_goto;
#elif defined(__wasm__)
    return (void*)interp_switch;
#else
    return (void*)interp_goto;
#endif
}
