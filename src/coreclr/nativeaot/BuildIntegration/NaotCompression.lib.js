// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Linked with "WasmUseBrowserCompression" instead of System.IO.Compression.Native and zlib. It implements the
// functions that "Interop.ZLib" imports ("CompressionNative_*", the zlib API over a "z_stream") with the
// CompressionStream and DecompressionStream of the host, so the managed deflate, zlib and gzip streams work
// unchanged. The host's streams are asynchronous, so the functions that wait for them ("Deflate" and "Inflate") are
// asynchronous: with JSPI ("WasmEnableJspi") the engine suspends the WebAssembly stack until the promise settles.
//
// Limits compared to zlib:
// - The compression level, the memory level and the strategy are ignored; the host picks them.
// - "Z_SYNC_FLUSH" and "Z_FULL_FLUSH" do not force the host to emit what it has buffered. "Z_FINISH" does.
// - Z_PARTIAL_FLUSH, Z_BLOCK and Z_TREES are not supported and give Z_STREAM_ERROR.
// - Several concatenated gzip members are not supported.
// - An invalid stream is reported when the host notices it, which can be only when the stream is finished.
//
// The layout of "z_stream" on WebAssembly (32 bit): next_in, next_out, msg, internal state, avail_in, avail_out.
addToLibrary({
    $naotCompression: {
        streams: {},
        nextId: 1,
        crcTable: null,
    },

    // Z_OK 0, Z_STREAM_END 1, Z_STREAM_ERROR -2, Z_DATA_ERROR -3, Z_BUF_ERROR -5.
    $naotCompressionCreate__deps: ['$naotCompression'],
    $naotCompressionCreate: (stream, compress, windowBits) => {
        const state = { compress, windowBits, format: null, writer: null, reader: null, queue: [], received: 0, offset: 0, closed: false, done: false, failed: false, pump: null };
        if (compress) {
            state.format = windowBits < 0 ? 'deflate-raw' : windowBits > 15 ? 'gzip' : 'deflate';
        } else if (windowBits < 0) {
            state.format = 'deflate-raw';
        } else if (windowBits >= 40) {
            state.format = null; // zlib or gzip, by the first byte of the input
        } else {
            state.format = windowBits >= 24 ? 'gzip' : 'deflate';
        }
        const id = naotCompression.nextId++;
        naotCompression.streams[id] = state;
        HEAPU32[(stream >> 2) + 3] = id;
        return state;
    },

    $naotCompressionOpen__deps: ['$naotCompression'],
    $naotCompressionOpen: (state, format) => {
        state.format = format;
        const transform = state.compress ? new CompressionStream(format) : new DecompressionStream(format);
        state.writer = transform.writable.getWriter();
        state.reader = transform.readable.getReader();
        // Collects the output as it appears, which also keeps the transform from stalling on a full queue.
        state.pump = (async () => {
            try {
                for (;;) {
                    const result = await state.reader.read();
                    if (result.done) break;
                    state.queue.push(result.value);
                    state.received += result.value.length;
                }
            } catch {
                state.failed = true;
            }
            state.done = true;
        })();
        // A failed write rejects both sides; the pump and the callers of write observe it.
        state.writer.closed.catch(() => { state.failed = true; });
    },

    $naotCompressionGet__deps: ['$naotCompression'],
    $naotCompressionGet: (stream) => naotCompression.streams[HEAPU32[(stream >> 2) + 3]],

    $naotCompressionRelease__deps: ['$naotCompression'],
    $naotCompressionRelease: (stream) => {
        const id = HEAPU32[(stream >> 2) + 3];
        const state = naotCompression.streams[id];
        if (state) {
            delete naotCompression.streams[id];
            if (state.writer) {
                state.writer.abort().catch(() => {});
                state.reader.cancel().catch(() => {});
            }
        }
        HEAPU32[(stream >> 2) + 3] = 0;
        return state;
    },

    // Copies the queued output to next_out, and returns the number of bytes.
    $naotCompressionDrain: (stream, state) => {
        const p = stream >> 2;
        let out = HEAPU32[p + 1];
        let available = HEAPU32[p + 5];
        let total = 0;
        while (available > 0 && state.queue.length > 0) {
            const chunk = state.queue[0];
            const count = Math.min(available, chunk.length - state.offset);
            HEAPU8.set(chunk.subarray(state.offset, state.offset + count), out);
            out += count;
            available -= count;
            total += count;
            state.offset += count;
            if (state.offset == chunk.length) {
                state.queue.shift();
                state.offset = 0;
            }
        }
        HEAPU32[p + 1] = out;
        HEAPU32[p + 5] = available;
        return total;
    },

    // A turn of the event loop that is cheaper than a timer: after it, the promise callbacks that were pending have run.
    $naotCompressionTurn: () => new Promise(resolve => {
        if (typeof setImmediate == 'function') {
            setImmediate(resolve);
        } else if (typeof MessageChannel == 'function') {
            const channel = new MessageChannel();
            channel.port1.onmessage = () => { channel.port1.close(); resolve(); };
            channel.port2.postMessage(0);
        } else {
            setTimeout(resolve, 0);
        }
    }),

    // Lets the pump collect what the transform produced for the data written so far. A decompressor emits output as
    // soon as it has the data for it. Browsers deliver it within the microtasks that follow the write, but NodeJS takes
    // a few turns of the event loop, and the caller may not call again after the last input, so for such a host there is
    // no better signal than waiting: first for the output to start, then until it has been quiet for a while. A
    // compressor buffers, so its output may come later and it does not wait.
    $naotCompressionSettle__deps: ['$naotCompressionTurn'],
    $naotCompressionSettle: async (state, wait) => {
        for (let i = 0; i < 8 && !state.done; i++) {
            await null;
        }
        const received = state.received;
        for (let i = 0; i < 8 && !state.done; i++) {
            await null;
        }
        if (!wait || state.done || (state.queue.length > 0 && state.received == received)) return;

        const start = performance.now();
        // The output starts: at most 250 milliseconds, as the data may need more input before it produces any.
        while (state.queue.length == 0 && !state.done && performance.now() - start < 250) {
            await naotCompressionTurn();
        }
        let quietTurns = 0;
        let quietSince = performance.now();
        let seen = state.received;
        while (!state.done && (quietTurns < 3 || performance.now() - quietSince < 15)) {
            await naotCompressionTurn();
            if (state.received != seen) {
                seen = state.received;
                quietTurns = 0;
                quietSince = performance.now();
            } else {
                quietTurns++;
            }
        }
    },

    $naotCompressionRun__deps: ['$naotCompressionOpen', '$naotCompressionSettle', '$naotCompressionDrain'],
    $naotCompressionRun: async (stream, state, flush) => {
        const p = stream >> 2;
        // Z_NO_FLUSH, Z_SYNC_FLUSH, Z_FULL_FLUSH and Z_FINISH.
        if (flush != 0 && flush != 2 && flush != 3 && flush != 4) {
            return -2;
        }

        let consumed = HEAPU32[p + 4];
        if (consumed > 0) {
            const input = HEAPU8.slice(HEAPU32[p], HEAPU32[p] + consumed);
            HEAPU32[p] += consumed;
            HEAPU32[p + 4] = 0;
            if (!state.writer) {
                naotCompressionOpen(state, state.format ?? (input[0] == 0x1f ? 'gzip' : 'deflate'));
            }
            try {
                await state.writer.write(input);
            } catch {
                state.failed = true;
                return -3;
            }
            await naotCompressionSettle(state, !state.compress || flush != 0);
        } else if (!state.writer && flush == 4) {
            naotCompressionOpen(state, state.format ?? 'deflate');
        }

        if (flush == 4 && state.writer && !state.closed) {
            state.closed = true;
            try {
                await state.writer.close();
                await state.pump;
            } catch {
                state.failed = true;
                return -3;
            }
        }

        const produced = naotCompressionDrain(stream, state);
        if (state.failed) {
            return -3;
        }
        if (state.closed && state.done && state.queue.length == 0) {
            return 1;
        }
        return consumed == 0 && produced == 0 ? -5 : 0;
    },

    CompressionNative_DeflateInit2_: (stream, level, method, windowBits, memLevel, strategy) => {
        naotCompressionCreate(stream, true, windowBits);
        HEAPU32[(stream >> 2) + 2] = 0;
        return 0;
    },
    CompressionNative_DeflateInit2___deps: ['$naotCompressionCreate'],

    CompressionNative_Deflate__async: true,
    CompressionNative_Deflate__deps: ['$naotCompressionGet', '$naotCompressionRun'],
    CompressionNative_Deflate: (stream, flush) => {
        const state = naotCompressionGet(stream);
        return state ? naotCompressionRun(stream, state, flush) : -2;
    },

    CompressionNative_DeflateEnd__deps: ['$naotCompressionRelease'],
    CompressionNative_DeflateEnd: (stream) => naotCompressionRelease(stream) ? 0 : -2,

    CompressionNative_DeflateReset__deps: ['$naotCompressionRelease', '$naotCompressionCreate'],
    CompressionNative_DeflateReset: (stream) => {
        const state = naotCompressionRelease(stream);
        if (!state) return -2;
        naotCompressionCreate(stream, true, state.windowBits);
        return 0;
    },

    CompressionNative_InflateInit2___deps: ['$naotCompressionCreate'],
    CompressionNative_InflateInit2_: (stream, windowBits) => {
        naotCompressionCreate(stream, false, windowBits);
        HEAPU32[(stream >> 2) + 2] = 0;
        return 0;
    },

    CompressionNative_InflateReset2___deps: ['$naotCompressionRelease', '$naotCompressionCreate'],
    CompressionNative_InflateReset2_: (stream, windowBits) => {
        naotCompressionRelease(stream);
        naotCompressionCreate(stream, false, windowBits);
        return 0;
    },

    CompressionNative_Inflate__async: true,
    CompressionNative_Inflate__deps: ['$naotCompressionGet', '$naotCompressionRun'],
    CompressionNative_Inflate: (stream, flush) => {
        const state = naotCompressionGet(stream);
        return state ? naotCompressionRun(stream, state, flush) : -2;
    },

    CompressionNative_InflateEnd__deps: ['$naotCompressionRelease'],
    CompressionNative_InflateEnd: (stream) => naotCompressionRelease(stream) ? 0 : -2,

    CompressionNative_Crc32__deps: ['$naotCompression'],
    CompressionNative_Crc32: (crc, buffer, length) => {
        let table = naotCompression.crcTable;
        if (!table) {
            table = naotCompression.crcTable = new Int32Array(256);
            for (let n = 0; n < 256; n++) {
                let c = n;
                for (let k = 0; k < 8; k++) c = (c & 1) ? (0xEDB88320 ^ (c >>> 1)) : (c >>> 1);
                table[n] = c;
            }
        }
        let c = ~crc;
        for (let i = 0; i < length; i++) {
            c = table[(c ^ HEAPU8[buffer + i]) & 0xFF] ^ (c >>> 8);
        }
        return ~c >>> 0;
    },

    CompressionNative_CompressBound: (length) => (length + (length >>> 12) + (length >>> 14) + (length >>> 25) + 13) >>> 0,
});
