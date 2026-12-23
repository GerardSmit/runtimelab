// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: the pollables of a socket of WASI preview 2, for the event loop.
//
// wasi-libc has no function which returns them, and the layout of its socket structures differs between the versions of
// the WASI SDK. Its "poll" collects them though, and passes them to "wasi:io/poll.poll" through the function
// "poll_poll" of the library. NativeAOT links with "--wrap=poll_poll", so that "poll" can be asked for one socket: the
// wrapper records the pollables and returns without waiting. All other calls go to the library's function.
// TODO-LLVM: wraps a function of wasi-libc; remove once the library exposes the pollables of a socket. See issue #709.

#include "pal_config.h"
#include "pal_errno.h"
#include "pal_networking.h"
#include "pal_utilities.h"

#include <errno.h>
#include <poll.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

// The types of the bindings of wasi-libc, which are part of the canonical ABI of the component model.
typedef struct { int32_t handle; } NaotPollable;
typedef struct { NaotPollable* ptr; size_t len; } NaotPollableList;
typedef struct { uint32_t* ptr; size_t len; } NaotReadyList;

// Weak: preview 1 and builds without "--wrap" have no such function.
extern void __real_poll_poll(NaotPollableList* pollables, NaotReadyList* ready) __attribute__((weak));
void __wrap_poll_poll(NaotPollableList* pollables, NaotReadyList* ready);

static int32_t* s_handles;
static int32_t s_capacity;
static int32_t s_count;
static bool s_overflow;

void __wrap_poll_poll(NaotPollableList* pollables, NaotReadyList* ready)
{
    if (s_handles == NULL)
    {
        __real_poll_poll(pollables, ready);
        return;
    }

    for (size_t i = 0; i < pollables->len; i++)
    {
        if (s_count == s_capacity)
        {
            s_overflow = true;
            break;
        }

        s_handles[s_count++] = pollables->ptr[i].handle;
    }

    ready->ptr = NULL;
    ready->len = 0;
}

// Returns in "handles" the pollables to wait for until the socket can be read or written. They belong to wasi-libc and
// live as long as the socket. "isReady" is set when there is nothing to wait for.
int32_t SystemNative_WasiGetSocketPollables(
    intptr_t socket, int32_t read, int32_t write, int32_t* handles, int32_t capacity, int32_t* count, int32_t* isReady)
{
    *count = 0;
    *isReady = 0;

    if (__real_poll_poll == NULL)
    {
        return Error_ENOSYS;
    }

    struct pollfd descriptor = { .fd = ToFileDescriptor(socket), .events = (short)((read ? POLLIN : 0) | (write ? POLLOUT : 0)) };
    if (descriptor.events == 0)
    {
        return Error_SUCCESS;
    }

    s_handles = handles;
    s_capacity = capacity;
    s_count = 0;
    s_overflow = false;

    // Without a timeout, so that the only pollables are the ones of the socket.
    int result = poll(&descriptor, 1, -1);
    s_handles = NULL;

    if (result < 0)
    {
        return SystemNative_ConvertErrorPlatformToPal(errno);
    }

    if (result > 0)
    {
        // "poll" has added a timeout of zero for a socket which is ready already.
        *isReady = 1;
    }
    else if (s_overflow)
    {
        // A pollable which is left out would leave its operation waiting forever.
        return Error_ENOBUFS;
    }
    else
    {
        *count = s_count;
    }

    return Error_SUCCESS;
}

// WASI SDK 35 ends a preview 2 process with "wasi:cli/exit.exit-with-code", which wasmtime only offers with
// "-S cli-exit-with-code". NativeAOT links with "--wrap=exit_exit_with_code" then, and the process ends as with SDK 33.
// TODO-LLVM: discards the exit code; remove once hosts offer "exit-with-code" by default. See issue #622.
typedef struct { bool is_err; } NaotExitStatus;
extern void exit_exit(NaotExitStatus* status) __attribute__((weak, noreturn));
void __wrap_exit_exit_with_code(uint8_t code);

void __wrap_exit_exit_with_code(uint8_t code)
{
    NaotExitStatus status = { .is_err = code != 0 };
    exit_exit(&status);
}
