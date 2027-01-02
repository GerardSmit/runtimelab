// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

// The thread-local variables which the generated code accesses directly by name. On Apple platforms, clang gives the
// variable of a C++ "thread_local" local symbol (code accesses it through a wrapper function), so it cannot be linked.
#ifdef TARGET_APPLE
#define LLVM_RUNTIME_THREAD_LOCAL __thread
#else
#define LLVM_RUNTIME_THREAD_LOCAL thread_local
#endif

// A variable that is a WebAssembly global, of which each thread has its own: address space 1 of LLVM. Accessing one
// takes 2 bytes of code instead of 7. It has no address. See "getOrCreateRuntimeFlag" in the LLVM JIT. The other targets
// use a thread-local variable. Cooperative threads (FEATURE_WASM_COOPERATIVE_THREADS) share the globals: a value that has
// to outlive a switch to another thread is restored in "Thread::EnterCooperativeModeForTrapCheck".
#ifdef HOST_WASM
#define LLVM_RUNTIME_WASM_GLOBAL __attribute__((address_space(1)))
#else
#define LLVM_RUNTIME_WASM_GLOBAL LLVM_RUNTIME_THREAD_LOCAL
#endif
