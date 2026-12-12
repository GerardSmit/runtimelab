// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Compression by the host's CompressionStream and DecompressionStream, called synchronously from .NET.
// The function is asynchronous ("__async"): with JSPI the engine suspends the WebAssembly stack until the
// promise settles, with Asyncify the code unwinds and rewinds it.
addToLibrary({
    // For the cost of a wait itself: a plain import, a promise that is already settled (a microtask) and
    // one that settles on the next turn of the event loop.
    NaotHost_Plain: function () { return 1; },
    NaotHost_Settled__async: true,
    NaotHost_Settled: async function () { await null; return 1; },
    NaotHost_NextTurn__async: true,
    NaotHost_NextTurn: function () { return new Promise(resolve => setTimeout(() => resolve(1), 0)); },

    NaotHost_Transform__async: true,
    NaotHost_Transform__deps: ['malloc'],
    // mode: 0 deflate-raw, 1 gzip, 2 deflate; +16 to decompress. Writes a malloc'ed buffer to *result and
    // returns its length, or -1 when the data is invalid.
    NaotHost_Transform: async function (mode, source, length, result) {
        const format = ['deflate-raw', 'gzip', 'deflate'][mode & 15];
        const input = HEAPU8.slice(source, source + length);
        const transform = (mode & 16) ? new DecompressionStream(format) : new CompressionStream(format);
        let output;
        try {
            output = new Uint8Array(await new Response(new Blob([input]).stream().pipeThrough(transform)).arrayBuffer());
        } catch {
            return -1;
        }
        // The memory may have grown while waiting, so the views are read again.
        const buffer = _malloc(output.length || 1);
        HEAPU8.set(output, buffer);
        HEAPU32[result >> 2] = buffer;
        return output.length;
    },
});
