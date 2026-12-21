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
