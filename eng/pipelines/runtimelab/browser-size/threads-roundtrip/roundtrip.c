// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The cost of the mechanism a threaded browser build uses for JS interop from other threads: the calling
// thread proxies the call to the main thread through Emscripten's proxying queue and waits (Atomics.wait)
// until the main thread has run it. Measures, from a worker thread:
// - a synchronous JS call proxied to the main thread;
// - waiting for a promise that settles on the main thread's next event loop turn;
// - CompressionStream over 1 MB, waited for synchronously;
// and the same JS call made directly on the main thread, for reference.
// Build: emcc -O2 -pthread -sPTHREAD_POOL_SIZE=1 -sEXIT_RUNTIME=1 roundtrip.c -o roundtrip.mjs (see run-prototypes.ps1)

#include <emscripten.h>
#include <emscripten/proxying.h>
#include <emscripten/threading.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>

EM_JS(int, js_add, (int a, int b), { return a + b; });

EM_JS(void, js_resolve_later, (em_proxying_ctx* ctx), {
    new Promise(resolve => setTimeout(resolve, 0)).then(() => _emscripten_proxy_finish(ctx));
});

EM_JS(void, js_compress, (em_proxying_ctx* ctx, const uint8_t* data, int length, int* result), {
    const input = HEAPU8.slice(data, data + length);
    new Response(new Blob([input]).stream().pipeThrough(new CompressionStream("deflate-raw"))).arrayBuffer().then(output => {
        HEAP32[result >> 2] = output.byteLength;
        _emscripten_proxy_finish(ctx);
    });
});

static em_proxying_queue* s_queue;
static volatile int s_sink;

static void call_add(void* arg) { s_sink += js_add(1, 2); }
static void call_resolve_later(em_proxying_ctx* ctx, void* arg) { js_resolve_later(ctx); }

typedef struct { const uint8_t* data; int length; int result; } compress_args;
static void call_compress(em_proxying_ctx* ctx, void* arg)
{
    compress_args* args = (compress_args*)arg;
    js_compress(ctx, args->data, args->length, &args->result);
}

#define CALLS 2000

static void* worker(void* unused)
{
    pthread_t main_thread = emscripten_main_runtime_thread_id();

    emscripten_proxy_sync(s_queue, main_thread, call_add, NULL);
    double start = emscripten_get_now();
    for (int i = 0; i < CALLS; i++) emscripten_proxy_sync(s_queue, main_thread, call_add, NULL);
    double sync_call = (emscripten_get_now() - start) * 1000 / CALLS;

    start = emscripten_get_now();
    for (int i = 0; i < CALLS / 10; i++) emscripten_proxy_sync_with_ctx(s_queue, main_thread, call_resolve_later, NULL);
    double promise_wait = (emscripten_get_now() - start) * 1000 / (CALLS / 10);

    int length = 1 << 20;
    uint8_t* data = malloc(length);
    for (int i = 0; i < length; i++) data[i] = (i % 251 < 120) ? 'a' : (uint8_t)(i % 7);
    compress_args args = { data, length, 0 };
    emscripten_proxy_sync_with_ctx(s_queue, main_thread, call_compress, &args);
    start = emscripten_get_now();
    for (int i = 0; i < 10; i++) emscripten_proxy_sync_with_ctx(s_queue, main_thread, call_compress, &args);
    double compress = (emscripten_get_now() - start) * 1000 / 10;

    printf("RESULT where=worker sync_call_us=%.2f promise_wait_us=%.2f compress_1mb_us=%.2f compressed=%d\n", sync_call, promise_wait, compress, args.result);
    printf(args.result > 0 ? "PASSED\n" : "FAILED\n");
    emscripten_force_exit(args.result > 0 ? 100 : 1);
    return NULL;
}

int main(void)
{
    double start = emscripten_get_now();
    for (int i = 0; i < CALLS; i++) s_sink += js_add(1, 2);
    printf("RESULT where=main sync_call_us=%.2f\n", (emscripten_get_now() - start) * 1000 / CALLS);

    s_queue = em_proxying_queue_create();
    pthread_t thread;
    pthread_create(&thread, NULL, worker, NULL);
    // The main thread returns to its event loop, where it runs the proxied calls and settles the promises.
    emscripten_exit_with_live_runtime();
    return 0;
}
