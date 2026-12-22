// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: linked into the apps that target WASI preview 1 (WasiVersion=p1) without threads. They use the runtime,
// the native libraries and the framework built for WASI preview 2, linked as a core module against the preview 1 C
// library of the WASI SDK. Two kinds of preview 2 functions are left, which this file implements on preview 1:
//
// - The preview 2 imports of the event loop and the timers of CoreLib (WasiEventLoop.cs, TimerQueue.Wasi.cs):
//   "wasi:clocks/monotonic-clock" and "wasi:io/poll". The compiler names a function imported with WasmImportLinkage
//   "__wasm_import_<length of the module>_<module>_<function>", and the linker binds that name to the definitions
//   below instead of importing it. A pollable here is a point in time on the monotonic clock, which is all that
//   CoreLib subscribes to; there are no streams or sockets to wait on.
// - The functions of the preview 2 C library that System.Native's networking calls: preview 1 has no sockets and
//   no name resolution. They fail with ENOTSUP, as the networking of a threaded build (also preview 1) does.
// - The functions of the asynchronous name lookups of System.Native (pal_dns_wasi.c). Starting one reports that it is not
//   supported, so the others are never reached.
// - The functions that asynchronous reads of stdin subscribe with (SystemNative_SubscribeStdin). Preview 1 cannot
//   wait for input and timers together, so the pollable of stdin is ready at once and the read then blocks.

#include <errno.h>
#include <netdb.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/socket.h>
#include <time.h>

namespace
{
    // The deadline of each pollable, on the monotonic clock, in nanoseconds. A handle is its index plus one, and 0
    // marks a free slot (a deadline is never 0: the clock starts at an arbitrary positive point).
    uint64_t* s_deadlines;
    int32_t s_deadlineCount;

    uint64_t MonotonicNow()
    {
        struct timespec ts;
        if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0)
        {
            abort();
        }
        return (uint64_t)ts.tv_sec * 1000000000 + (uint64_t)ts.tv_nsec;
    }

    int32_t AddPollable(uint64_t deadline)
    {
        if (deadline == 0)
        {
            deadline = 1;
        }

        int32_t index = 0;
        while (index < s_deadlineCount && s_deadlines[index] != 0)
        {
            index++;
        }

        if (index == s_deadlineCount)
        {
            int32_t newCount = s_deadlineCount == 0 ? 16 : s_deadlineCount * 2;
            uint64_t* newDeadlines = (uint64_t*)realloc(s_deadlines, sizeof(uint64_t) * newCount);
            if (newDeadlines == nullptr)
            {
                abort();
            }
            for (int32_t i = s_deadlineCount; i < newCount; i++)
            {
                newDeadlines[i] = 0;
            }
            s_deadlines = newDeadlines;
            s_deadlineCount = newCount;
        }

        s_deadlines[index] = deadline;
        return index + 1;
    }

    // The deadline of a pollable, or 0 for a handle that this file did not create.
    uint64_t GetDeadline(int32_t handle)
    {
        return (handle > 0 && handle <= s_deadlineCount) ? s_deadlines[handle - 1] : 0;
    }

    void SleepUntil(uint64_t deadline)
    {
        uint64_t now = MonotonicNow();
        while (now < deadline)
        {
            uint64_t duration = deadline - now;
            struct timespec ts;
            ts.tv_sec = (time_t)(duration / 1000000000);
            ts.tv_nsec = (long)(duration % 1000000000);
            nanosleep(&ts, nullptr);
            now = MonotonicNow();
        }
    }

    [[noreturn]] void FailUnknownPollable(int32_t handle)
    {
        fprintf(stderr, "Pollable %d can't be waited for: WASI preview 1 only supports timers.\n", (int)handle);
        abort();
    }
}

// wasi:clocks/monotonic-clock@0.2.8
extern "C" int64_t WasiPreview1_MonotonicClockNow() __asm__("__wasm_import_33_wasi:clocks/monotonic-clock@0.2.8_now");
extern "C" int64_t WasiPreview1_MonotonicClockNow()
{
    return (int64_t)MonotonicNow();
}

extern "C" int64_t WasiPreview1_MonotonicClockResolution() __asm__("__wasm_import_33_wasi:clocks/monotonic-clock@0.2.8_resolution");
extern "C" int64_t WasiPreview1_MonotonicClockResolution()
{
    struct timespec ts;
    if (clock_getres(CLOCK_MONOTONIC, &ts) != 0)
    {
        return 1;
    }
    return (int64_t)ts.tv_sec * 1000000000 + (int64_t)ts.tv_nsec;
}

extern "C" int32_t WasiPreview1_MonotonicClockSubscribeInstant(int64_t when) __asm__("__wasm_import_33_wasi:clocks/monotonic-clock@0.2.8_subscribe-instant");
extern "C" int32_t WasiPreview1_MonotonicClockSubscribeInstant(int64_t when)
{
    return AddPollable((uint64_t)when);
}

extern "C" int32_t WasiPreview1_MonotonicClockSubscribeDuration(int64_t duration) __asm__("__wasm_import_33_wasi:clocks/monotonic-clock@0.2.8_subscribe-duration");
extern "C" int32_t WasiPreview1_MonotonicClockSubscribeDuration(int64_t duration)
{
    uint64_t now = MonotonicNow();
    uint64_t deadline = now + (uint64_t)duration;
    // The duration is unsigned in WIT: a deadline beyond the clock's range never comes.
    return AddPollable(deadline < now ? UINT64_MAX : deadline);
}

// wasi:io/poll@0.2.8
extern "C" void WasiPreview1_PollableDrop(int32_t handle) __asm__("__wasm_import_18_wasi:io/poll@0.2.8_[resource-drop]pollable");
extern "C" void WasiPreview1_PollableDrop(int32_t handle)
{
    if (GetDeadline(handle) != 0)
    {
        s_deadlines[handle - 1] = 0;
    }
}

extern "C" int32_t WasiPreview1_PollableReady(int32_t handle) __asm__("__wasm_import_18_wasi:io/poll@0.2.8_[method]pollable.ready");
extern "C" int32_t WasiPreview1_PollableReady(int32_t handle)
{
    uint64_t deadline = GetDeadline(handle);
    if (deadline == 0)
    {
        FailUnknownPollable(handle);
    }
    return MonotonicNow() >= deadline ? 1 : 0;
}

extern "C" void WasiPreview1_PollableBlock(int32_t handle) __asm__("__wasm_import_18_wasi:io/poll@0.2.8_[method]pollable.block");
extern "C" void WasiPreview1_PollableBlock(int32_t handle)
{
    uint64_t deadline = GetDeadline(handle);
    if (deadline == 0)
    {
        FailUnknownPollable(handle);
    }
    SleepUntil(deadline);
}

// "poll: func(in: list<borrow<pollable>>) -> list<u32>": the result is a pointer and a length at "result", and the
// caller frees the list with free().
extern "C" void WasiPreview1_Poll(const int32_t* handles, int32_t count, int32_t* result) __asm__("__wasm_import_18_wasi:io/poll@0.2.8_poll");
extern "C" void WasiPreview1_Poll(const int32_t* handles, int32_t count, int32_t* result)
{
    if (count <= 0)
    {
        abort();
    }

    uint64_t earliest = UINT64_MAX;
    for (int32_t i = 0; i < count; i++)
    {
        uint64_t deadline = GetDeadline(handles[i]);
        if (deadline == 0)
        {
            FailUnknownPollable(handles[i]);
        }
        if (deadline < earliest)
        {
            earliest = deadline;
        }
    }

    SleepUntil(earliest);

    uint32_t* ready = (uint32_t*)malloc(sizeof(uint32_t) * count);
    if (ready == nullptr)
    {
        abort();
    }

    uint64_t now = MonotonicNow();
    int32_t readyCount = 0;
    for (int32_t i = 0; i < count; i++)
    {
        if (now >= GetDeadline(handles[i]))
        {
            ready[readyCount++] = (uint32_t)i;
        }
    }

    result[0] = (int32_t)(intptr_t)ready;
    result[1] = readyCount;
}

// The networking functions of the preview 2 C library that preview 1 does not have.
extern "C" int socket(int, int, int)
{
    errno = ENOTSUP;
    return -1;
}

extern "C" int bind(int, const struct sockaddr*, socklen_t)
{
    errno = ENOTSUP;
    return -1;
}

extern "C" int connect(int, const struct sockaddr*, socklen_t)
{
    errno = ENOTSUP;
    return -1;
}

extern "C" int listen(int, int)
{
    errno = ENOTSUP;
    return -1;
}

extern "C" int getpeername(int, struct sockaddr*, socklen_t*)
{
    errno = ENOTSUP;
    return -1;
}

extern "C" int getsockname(int, struct sockaddr*, socklen_t*)
{
    errno = ENOTSUP;
    return -1;
}

extern "C" int setsockopt(int, int, int, const void*, socklen_t)
{
    errno = ENOTSUP;
    return -1;
}

extern "C" ssize_t recvfrom(int, void*, size_t, int, struct sockaddr*, socklen_t*)
{
    errno = ENOTSUP;
    return -1;
}

extern "C" ssize_t sendto(int, const void*, size_t, int, const struct sockaddr*, socklen_t)
{
    errno = ENOTSUP;
    return -1;
}

extern "C" int getaddrinfo(const char*, const char*, const struct addrinfo*, struct addrinfo** result)
{
    *result = nullptr;
    return EAI_FAIL;
}

extern "C" void freeaddrinfo(struct addrinfo*)
{
}

extern "C" int getnameinfo(const struct sockaddr*, socklen_t, char*, socklen_t, char*, socklen_t, int)
{
    return EAI_FAIL;
}

extern "C" const char* gai_strerror(int)
{
    return "Name resolution is not supported on WASI preview 1";
}

// The private functions of the preview 2 C library that System.Native reads the state of a socket with
// (SystemNative_GetWasiSocketDescriptor, SystemNative_WasiSubscribeSocketPollable). No descriptor is a socket here.
extern "C" void* descriptor_table_get_ref(int)
{
    return nullptr;
}

typedef struct { int32_t handle; } WasiPreview1Handle;

// The only input stream is the one of stdin.
static const int32_t StdinStreamHandle = 1;

extern "C" WasiPreview1Handle instance_network_instance_network()
{
    return { 0 };
}

extern "C" WasiPreview1Handle network_borrow_network(WasiPreview1Handle self)
{
    return self;
}

extern "C" bool ip_name_lookup_resolve_addresses(WasiPreview1Handle, void*, WasiPreview1Handle*, uint8_t* error)
{
    *error = 2; // NETWORK_ERROR_CODE_NOT_SUPPORTED
    return false;
}

extern "C" WasiPreview1Handle ip_name_lookup_borrow_resolve_address_stream(WasiPreview1Handle self)
{
    return self;
}

extern "C" bool ip_name_lookup_method_resolve_address_stream_resolve_next_address(WasiPreview1Handle, void*, uint8_t*)
{
    abort();
}

extern "C" WasiPreview1Handle ip_name_lookup_method_resolve_address_stream_subscribe(WasiPreview1Handle self)
{
    FailUnknownPollable(self.handle);
}

extern "C" void ip_name_lookup_resolve_address_stream_drop_own(WasiPreview1Handle)
{
}

extern "C" WasiPreview1Handle stdin_get_stdin()
{
    return { StdinStreamHandle };
}

extern "C" WasiPreview1Handle streams_borrow_input_stream(WasiPreview1Handle self)
{
    return self;
}

extern "C" WasiPreview1Handle streams_method_input_stream_subscribe(WasiPreview1Handle self)
{
    if (self.handle != StdinStreamHandle)
    {
        FailUnknownPollable(self.handle);
    }

    // A deadline which has passed.
    return { AddPollable(1) };
}

extern "C" WasiPreview1Handle streams_method_output_stream_subscribe(WasiPreview1Handle self)
{
    FailUnknownPollable(self.handle);
}

extern "C" WasiPreview1Handle tcp_method_tcp_socket_subscribe(WasiPreview1Handle self)
{
    FailUnknownPollable(self.handle);
}

extern "C" WasiPreview1Handle udp_method_udp_socket_subscribe(WasiPreview1Handle self)
{
    FailUnknownPollable(self.handle);
}

extern "C" WasiPreview1Handle udp_method_incoming_datagram_stream_subscribe(WasiPreview1Handle self)
{
    FailUnknownPollable(self.handle);
}

extern "C" WasiPreview1Handle udp_method_outgoing_datagram_stream_subscribe(WasiPreview1Handle self)
{
    FailUnknownPollable(self.handle);
}
