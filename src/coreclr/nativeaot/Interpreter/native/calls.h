// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* The parts of calls that "loop.c" does not need for plain ones. */

/* Where a delegate holds its first argument, and what C# does for the loop. */
static int interp_delegate_target;
static void (*interp_prepare)(void* stack, int method);
static void (*interp_resolve)(void* stack, int method, int data, uint8_t* self);
static void (*interp_resolve_stub)(void* stack, int64_t* self, intptr_t stub);
/* Where the closure of a compiled method holds how to call it. */
static int interp_closure_call, interp_closure_code;
/* Where a delegate with more targets holds them, and their number. */
static int interp_delegate_helper, interp_delegate_count;
/* What "calli" runs for the pointers that the interpreter made. C# adds at the front of a bucket and never changes an entry. */
typedef struct PointerTarget { struct PointerTarget* Next; void* Pointer; NativeMethod* Method; struct HostCall* Call; } PointerTarget;
static PointerTarget** interp_pointers;
static PointerTarget* find_pointer(const void* pointer) {
    PointerTarget* entry = __atomic_load_n(&interp_pointers[((uintptr_t)pointer >> 3) & 255], __ATOMIC_ACQUIRE);
    while (entry != NULL && entry->Pointer != pointer) entry = entry->Next;
    return entry; }
void interp_calls_init(int delegateTarget, int closureCall, int closureCode, int delegateHelper, int delegateCount, PointerTarget** pointers, void* prepare, void* resolve, void* resolveStub) {
    interp_closure_call = closureCall; interp_closure_code = closureCode; interp_pointers = pointers;
    interp_delegate_target = delegateTarget; interp_delegate_helper = delegateHelper; interp_delegate_count = delegateCount; interp_prepare = (void (*)(void*, int))prepare;
    interp_resolve = (void (*)(void*, int, int, uint8_t*))resolve; interp_resolve_stub = (void (*)(void*, int64_t*, intptr_t))resolveStub; }

/* A compiled method that is called through the thunk of reflection. Each parameter is its size and whether it is a
   reference. Keep in sync with "HostMethod.NativeCall". */
typedef struct HostCall { void* Thunk; void* Code; int Shape, Flags, Result, Count; void* BoxType; int BoxSize; } HostCall;
/* "CallBoxes": shared code that needs "this" boxed. "CallNullable": a method of "Nullable", which only copies memory. Then
   "Shape" says which one, "Code" is the offset of the value, and "Result" and "BoxSize" are its kind and size. */
enum { CallStatic = 1, CallUnboxed = 2, CallReturnsReference = 4, CallBoxes = 8, CallNullable = 16 };

#define PREPARE(target) interp_prepare(stack, target->Id);
#define RESOLVE interp_resolve(stack, state->Method->Id, ip[2], fp + ip[1]);
extern int RhpHasSufficientExecutionStack(void* stack);
static int chunk_fits(void* stack, NativeMethod* method);
static void run_chunk(void* stack, AllocContext* alloc, NativeMethod* method, uint8_t* args);
#define CHUNK_FITS(method) chunk_fits(stack, method)
#define RUN_CHUNK(method, args) run_chunk(stack, state->Alloc, method, args);

static int call_boxed(void* stack, AllocContext* alloc, const HostCall* call, uint8_t* args, void* code, NativeMethod* target, int adjust,
    void* type, int size, int copy);
static int call_multicast(void* stack, AllocContext* alloc, uint8_t* args, int argsSize, int resultSize);
static void host_pointers(const HostCall* call, uint8_t* arg, void** pointers) {
    const int* parameters = (const int*)(call + 1);
    for (int i = 0; i < call->Count; i++) {
        pointers[i] = parameters[i] & 1 ? *(void**)arg : arg;
        arg += ((parameters[i] >> 8) + 7) & ~7;
    } }

/* Returns 0 if C# has to throw or to do what is rare. */
static __attribute__((noinline)) int call_nullable(void* stack, const HostCall* call, uint8_t* args) {
    uint8_t* self = *(uint8_t**)args;
    if (self == NULL) return 0;
    uint8_t* value = self + (intptr_t)call->Code;
    int size = call->BoxSize;
    switch (call->Shape) {
        case 1: *self = 1; copy_barrier(stack, value, args + 8, size); return 1; /* The constructor. */
        case 2: *(int32_t*)args = *self; return 1; /* HasValue */
        case 3: if (!*self) return 0; break; /* Value */
        case 5: if (!*self) { __builtin_memmove(args, args + 8, (size + 7) & ~7); return 1; } break; /* GetValueOrDefault(T) */
    }
    __builtin_memmove(args, value, size);
    normalize(call->Result, args);
    return 1; }

/* "code" is the override to call, or null for the method itself. Returns 0, having done nothing, if C# has to do it.
   The pointers that the thunk gets are into the frame, which keeps what they point to alive. */
static __attribute__((noinline)) int call_host(void* stack, const HostCall* call, uint8_t* args, void* code) {
    if (call == NULL || call->Count > 32) return 0;
    if (call->Flags & CallNullable) return call_nullable(stack, call, args);
    uint8_t* self = NULL;
    uint8_t* arg = args;
    if (!(call->Flags & CallStatic)) {
        self = *(uint8_t**)args;
        if (self == NULL) return 0;
        if (code == NULL && (call->Flags & CallBoxes)) return call_boxed(stack, NULL, call, args, call->Code, NULL, 0, call->BoxType, call->BoxSize, 1);
        /* The thunk calls the method as if its "this" is boxed. */
        if (code == NULL && (call->Flags & CallUnboxed)) self -= sizeof(void*);
        arg += 8;
    }
    void* pointers[33];
    host_pointers(call, arg, pointers);
    if (code == NULL) code = call->Code;
    void* returned = ((void* (*)(void*, void*, void*, void*, void**))call->Thunk)(stack, code, &self, args, pointers);
    if (call->Flags & CallReturnsReference) *(void**)args = returned;
    else normalize(call->Result, args);
    return 1; }

/* A delegate to a compiled method whose type is of a loaded assembly. Like "call_host", with the target of the closure. */
static __attribute__((noinline)) int call_bound(void* stack, uint8_t* args, const uint8_t* closure) {
    const HostCall* call = *(const HostCall* const*)(closure + interp_closure_call);
    if (call == NULL || call->Count > 32 || (call->Flags & (CallBoxes | CallNullable))) return 0;
    void* code = *(void* const*)(closure + interp_closure_code);
    if (!(call->Flags & CallStatic) || *(closure + interp_closure.PassTarget)) {
        uint8_t* target = *(uint8_t* const*)(closure + interp_closure.Target);
        if (!(call->Flags & CallStatic)) {
            if (target == NULL) return 0;
            if (call->Flags & CallUnboxed) target += sizeof(void*);
        }
        *(uint8_t**)args = target;
    } else {
        const int* parameters = (const int*)(call + 1);
        int size = 0;
        for (int i = 0; i < call->Count; i++) size += ((parameters[i] >> 8) + 7) & ~7;
        __builtin_memmove(args, args + 8, size);
    }
    return call_host(stack, call, args, code); }
#define HOST_CALL state->Method->HostCalls[ip[2]]
#define CALL_THUNK(code) { int isDone = call_host(stack, HOST_CALL, args, code); CHECK_THROWN if (!isDone) goto Leave; }

/* A delegate with one interpreted method has a closure as its first argument. A static method without a target gets
   the arguments moved over the delegate. The closure is read again after everything that can start a GC, which keeps the
   delegate in place but not the closure. Other delegates of the app are called like its methods. */
#define CALL_DELEGATE { uint8_t* self = *(uint8_t**)(fp + ip[1]); if (self == NULL) goto Leave; \
    uint8_t* closure = *(uint8_t**)(self + interp_delegate_target); \
    if (closure == NULL || *(void**)closure != interp_closure.Type) { SLOW uint8_t* args = fp + ip[1]; \
        if (HOST_CALL != NULL) { CALL_THUNK(0) } else { int isDone = call_multicast(stack, state->Alloc, args, ip[3], ip[4]); CHECK_THROWN if (!isDone) goto Leave; } \
        ip += 5; continue; } \
    NativeMethod* target = *(NativeMethod**)(closure + interp_closure.Native); \
    if (target == NULL) { SLOW int isDone = call_bound(stack, fp + ip[1], closure); CHECK_THROWN if (!isDone) goto Leave; ip += 5; continue; } \
    INVOKE(target, closure = *(uint8_t**)(*(uint8_t**)callee + interp_delegate_target); if (*(closure + interp_closure.PassTarget) || target->StaticArgs < 0) \
        *(uint8_t**)callee = *(uint8_t**)(closure + interp_closure.Target) + *(intptr_t*)(closure + interp_closure.Adjust); \
        else __builtin_memmove(callee, callee + 8, target->StaticArgs);, 5) } continue;

/* "shape" is the flags of the result, its size, the number of parameters, and for each one its size, whether the stub
   gets a pointer to it, and its kind if it is a small integer. See "DescribeShape". */
enum { ResultByReference = 1, ResultHasReferences = 2, ResultStruct = 4 };

/* Copies the arguments from the slots of a stub to a frame. Returns where the result goes, if the stub was given that. */
static __attribute__((noinline)) uint8_t* load_args(const int* shape, int skip, const int64_t* from, uint8_t* to) {
    uint8_t* result = shape[0] & ResultByReference ? *(uint8_t* const*)from++ : NULL;
    for (int i = skip; i < shape[2]; i++, from++) {
        int size = shape[3 + i] >> 8, kind = shape[3 + i] & 0xF;
        const uint8_t* value = shape[3 + i] & 0x10 ? *(const uint8_t* const*)from : (const uint8_t*)from;
        if (kind != 0) { *(int32_t*)to = *(const int32_t*)value; normalize(kind, to); }
        else __builtin_memmove(to, value, size);
        to += (size + 7) & ~7;
    }
    return result; }

static __attribute__((noinline)) void store_result(const int* shape, uint8_t* result, const uint8_t* from, int64_t* args) {
    int flags = shape[0], size = shape[1];
    if (flags & ResultByReference) {
        int done = 0;
        /* The result can be in an object. The barrier does no harm for words that are not references. */
        if (flags & ResultHasReferences)
            for (; done + (int)sizeof(void*) <= size; done += sizeof(void*)) RhpCheckedAssignRef(result + done, *(void* const*)(from + done));
        __builtin_memmove(result + done, from + done, size - done);
    } else if (flags & ResultStruct) {
        /* It has only one field, and the caller takes that for a whole number. */
        args[0] = 0;
        __builtin_memmove(args, from, size);
    } else args[0] = *(const int64_t*)from; }
