// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

#include <stdint.h>

// On macOS, each access to a thread-local variable is a call to the dynamic loader, which also takes registers from
// the caller. Generated code has a shadow stack pointer everywhere and finds the data of the current thread through
// it instead: the runtime maps the shadow stack of each thread at a multiple of SHADOW_STACK_MAPPING_ALIGNMENT, and
// the mapping is smaller than that. Clearing the low bits of any pointer into the mapping therefore gives its start,
// where this header is. The stack itself, which the GC scans, begins behind the header.
//
// - m_pThread is the current thread. m_pShadowStackLimit and m_pNativeStackLimit are copies of the thread-local
//   variables "RhpShadowStackLimit" and "RhpNativeStackLimit", which the runtime itself keeps using. The runtime
//   writes these fields before managed code runs on the thread, and never changes them.
// - m_threadStaticRoot is the root of the inlined thread statics (see "InlinedThreadStaticRoot"), zero at first. It
//   takes the place of the thread-local variable "tls_InlinedThreadStatics", so all generated code has to use it.
//
// Other systems compute the address of a thread-local variable with a few instructions, and have no header. The
// runtime (TARGET_OSX) and the JIT (see "hasShadowStackHeader") have to agree on this.
static const uint64_t SHADOW_STACK_MAPPING_ALIGNMENT = 1ull << 32;

// StackOverflow.cpp checks these against the structure.
static const unsigned OFFSETOF__ShadowStackHeader__m_pThread = 0x0;
static const unsigned OFFSETOF__ShadowStackHeader__m_threadStaticRoot = 0x8;
static const unsigned OFFSETOF__ShadowStackHeader__m_pShadowStackLimit = 0x20;
static const unsigned OFFSETOF__ShadowStackHeader__m_pNativeStackLimit = 0x28;
