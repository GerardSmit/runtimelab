// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The application owns this control block and the helper's separate stack.
// Keep these offsets and states in sync with the Wasm collector.
const STATE = 0, HEAP = 1, MARKS = 2, SWEEPS = 3, STACK = 4, VERSION = 5, ENABLED = 6;
const OFFLINE = 0, IDLE = 1, MARK = 2, SWEEP = 3, WORKING = 4, FINISHED = 5, STOPPING = 6, FAILED = 7;
const ABI = 0x47430101;
const threads = typeof process !== "undefined" && process.versions?.node ? await import("node:worker_threads") : null;

function publish(control, state) {
    Atomics.store(control, STATE, state);
    Atomics.notify(control, STATE);
}

function run({ memory, offset, workerModule }, post) {
    const control = new Int32Array(memory.buffer, offset, 7);
    try {
        // Only instantiate the matching helper. It has no application data
        // segments or start function, so it leaves the live runtime intact.
        const ex = new WebAssembly.Instance(workerModule, { env: { memory } }).exports;
        ex.__stack_pointer.value = Atomics.load(control, STACK);
        if (typeof ex.WasmGCProcess !== "function")
            throw new Error("Missing WasmGCProcess export");
        Atomics.compareExchange(control, STATE, OFFLINE, IDLE);
        post("ready");

        for (;;) {
            // Read the detach flag first. If stop() has cleared it, this
            // state load must also see any request queued before detach.
            const enabled = Atomics.load(control, ENABLED);
            const job = Atomics.load(control, STATE);
            if (job === MARK || job === SWEEP) {
                if (Atomics.compareExchange(control, STATE, job, WORKING) !== job)
                    continue;
                ex.WasmGCProcess(Atomics.load(control, HEAP), job);
                Atomics.add(control, job === MARK ? MARKS : SWEEPS, 1);
                publish(control, FINISHED);
                continue;
            }

            // Always finish a pending request, even on detach. Only the
            // application consumes FINISHED. Recheck ENABLED periodically
            // in case stop notified just before we started waiting on it.
            if (job === STOPPING || !enabled)
                break;
            if (job !== IDLE && job !== FINISHED)
                throw new Error(`Unexpected GC worker state ${job}`);
            Atomics.wait(control, STATE, job, job === FINISHED ? 100 : undefined);
        }
        post("stopped");
    } catch (error) {
        // The application may be blocked in Wasm and unable to receive
        // a JavaScript error event. Wake that wait before reporting it.
        publish(control, FAILED);
        throw error;
    }
}

if (threads?.workerData?.wasmGCWorkerABI === ABI) {
    run(threads.workerData, message => threads.parentPort.postMessage(message));
} else if (!threads && new URL(import.meta.url).searchParams.has("wasm-gc-worker")) {
    self.addEventListener("message", event => run(event.data, message => self.postMessage(message)), { once: true });
}

async function waitFor(promise, operation) {
    let timer;
    try {
        await Promise.race([promise, new Promise((_, reject) => {
            timer = setTimeout(() => reject(new Error(`GC worker timed out during ${operation}`)), 10000);
        })]);
    } finally {
        clearTimeout(timer);
    }
}

// Call start and stop only while the managed application is parked. The
// fixed-size control view stays valid across shared linear memory growth.
export async function startGCWorker(ex, workerModule) {
    const memory = ex.memory;
    if (typeof SharedArrayBuffer === "undefined" || !(memory?.buffer instanceof SharedArrayBuffer))
        throw new Error("GC worker requires shared Wasm memory and cross-origin isolation in browsers");
    const offset = ex.WasmGCWorkerControl() >>> 0;
    const control = new Int32Array(memory.buffer, offset, 7);
    if (Atomics.load(control, VERSION) !== ABI || !Atomics.load(control, STACK))
        throw new Error("Incompatible GC worker control block");
    try {
        Atomics.wait(control, STATE, OFFLINE, 0);
    } catch {
        throw new Error("The C# host must support blocking Atomics.wait. Run it in a dedicated browser worker.");
    }
    const state = Atomics.load(control, STATE);
    if ((state !== OFFLINE && state !== FINISHED) || Atomics.compareExchange(control, ENABLED, 0, 1) !== 0)
        throw new Error("GC worker is already attached or unavailable");

    let worker, failure, stopped = false, stopping;
    let ready, joined;
    const started = new Promise(resolve => { ready = resolve; });
    const done = new Promise(resolve => { joined = resolve; });
    function fail(error) {
        if (failure || stopped)
            return;
        failure = error;
        publish(control, FAILED);
        Atomics.store(control, ENABLED, 0);
        ready();
        joined();
    }
    function receive(message) {
        if (message === "ready")
            ready();
        else if (message === "stopped") {
            stopped = true;
            joined();
        }
    }

    try {
        const data = { memory, offset, workerModule, wasmGCWorkerABI: ABI };
        const url = new URL(import.meta.url);
        if (threads) {
            worker = new threads.Worker(url, { workerData: data, execArgv: [] });
            worker.on("message", receive);
            worker.on("error", fail);
            worker.on("exit", code => fail(new Error(`GC worker exited unexpectedly (${code})`)));
        } else {
            url.searchParams.set("wasm-gc-worker", "");
            worker = new Worker(url, { type: "module", name: "Wasm GC" });
            worker.onmessage = event => receive(event.data);
            worker.onerror = event => fail(new Error(event.message || "GC worker failed"));
            worker.postMessage(data);
        }
        await waitFor(started, "startup");
        if (failure)
            throw failure;
    } catch (error) {
        fail(error);
        await worker?.terminate();
        throw error;
    }

    async function stop() {
        Atomics.store(control, ENABLED, 0);
        Atomics.compareExchange(control, STATE, IDLE, STOPPING);
        Atomics.notify(control, STATE);
        try {
            await waitFor(done, "shutdown");
            if (failure)
                throw failure;
        } catch (error) {
            fail(error);
            throw error;
        } finally {
            await worker.terminate();
            Atomics.compareExchange(control, STATE, STOPPING, OFFLINE);
        }
    }
    return {
        stats: () => ({ marks: Atomics.load(control, MARKS) >>> 0, sweeps: Atomics.load(control, SWEEPS) >>> 0 }),
        stop: () => stopping ??= stop(),
    };
}
