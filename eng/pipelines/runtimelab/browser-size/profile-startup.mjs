// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Profiles the startup of a published browser application in a headless Chrome: serves the files, loads the page
// until a JS expression becomes true (e.g. the first render), and reports where the time went:
// - the download of the module (Resource Timing);
// - the compilation of the module (V8's wasm trace events, on all threads);
// - the main thread's CPU time by part: the JS of the loader, the runtime (GC, startup), the managed code per
//   assembly and namespace, class constructors, ... from the CPU profiler, with the module's functions named
//   from the linker map (the "--linkmap" of a publish with IlcGenerateMstatFile=true).
// Usage: node profile-startup.mjs --root <dir> --page <index.html> --ready "<JS expression>" --wasm <module>
//        [--linkmap <map>] [--runs 5] [--js-flags "--liftoff-only"] [--interval 100] [--top 25] [--profile false]
//        [--warm 1] [--focus <function name part> [--depth 5]] [--dump-lazy <file>]

import { spawn } from "node:child_process";
import { existsSync, readFileSync, readdirSync, writeFileSync } from "node:fs";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { basename, delimiter, dirname, extname, join, normalize } from "node:path";

const args = Object.fromEntries(process.argv.slice(2).reduce((acc, arg, i, all) => {
    if (arg.startsWith("--")) acc.push([arg.slice(2), all[i + 1]]);
    return acc;
}, []));
const runs = Number(args.runs ?? 5);
const top = Number(args.top ?? 25);
const interval = Number(args.interval ?? 100);
// "--profile false" only times the startup, without the tracing and the profiler and their overhead.
const profiling = args.profile !== "false";
// "--warm n": n visits before the measured one, each followed by a pause in which Chrome may cache the compiled code.
const warm = Number(args.warm ?? 0);

// ---- The module's functions, named from the linker map ----

function readFunctions(bytes) {
    let pos = 8;
    const u32 = () => { let r = 0, s = 0, b; do { b = bytes[pos++]; r |= (b & 0x7f) << s; s += 7; } while (b & 0x80); return r >>> 0; };
    const functions = [];
    functions.imported = 0;
    while (pos < bytes.length) {
        const id = bytes[pos++];
        const size = u32();
        const end = pos + size;
        if (id === 2) {
            const name = () => { const len = u32(); pos += len; };
            for (let n = u32(), i = 0; i < n; i++) {
                name(); name();
                const kind = bytes[pos++];
                if (kind === 0) { u32(); functions.imported++; }
                else if (kind === 1) { pos++; const flags = u32(); u32(); if (flags & 1) u32(); }
                else if (kind === 2) { const flags = u32(); u32(); if (flags & 1) u32(); }
                else if (kind === 3) { pos += 2; }
                else if (kind === 4) { pos++; u32(); }
            }
        }
        if (id === 10) {
            for (let n = u32(), i = 0; i < n; i++) {
                const start = pos;
                const len = u32();
                functions.push({ start, end: pos + len });
                pos += len;
            }
        }
        pos = end;
    }
    return functions;
}

function readCodeSymbols(path) {
    const symbols = [];
    let section = null;
    for (const line of readFileSync(path, "utf8").split(/\r?\n/).slice(1)) {
        const m = /^\s*(\S+)\s+([0-9a-f]+)\s+([0-9a-f]+) (\s*)(.*)$/.exec(line);
        if (!m) continue;
        const [, , , , indent, text] = m;
        if (indent.length === 0) { if (!text.startsWith(".")) section = text; continue; }
        if (indent.length !== 8 || section !== "CODE") continue;
        const paren = text.lastIndexOf(":(");
        symbols.push({ file: paren >= 0 ? text.slice(0, paren) : text, symbol: paren >= 0 ? text.slice(paren + 2, -1) : text });
    }
    return symbols;
}

const functions = readFunctions(readFileSync(args.wasm));
const symbols = args.linkmap ? readCodeSymbols(args.linkmap) : [];
const named = symbols.length === functions.length;
if (args.linkmap && !named) console.log(`warning: ${symbols.length} functions in the map, ${functions.length} in the module; names are not used`);

const assemblies = (() => {
    const names = new Set(["System.Private.CoreLib"]);
    if (args.linkmap) {
        for (const file of readdirSync(dirname(args.linkmap)).filter(f => f.endsWith(".ilc.rsp"))) {
            for (const line of readFileSync(join(dirname(args.linkmap), file), "utf8").split(/\r?\n/)) {
                const m = /^(?:-r:)?(.+\.dll)$/.exec(line.trim());
                if (m) names.add(basename(m[1].replace(/"/g, ""), ".dll"));
            }
        }
    }
    return [...names].map(n => ({ name: n, prefix: n.replace(/^System\.Private\./, "S_P_").replace(/[^A-Za-z0-9]/g, "_") + "_" }))
        .sort((a, b) => b.prefix.length - a.prefix.length);
})();

// The function at a byte offset of the module (V8 reports the offset of a wasm frame's function as its column).
function functionAt(offset) {
    let lo = 0, hi = functions.length - 1;
    while (lo <= hi) {
        const mid = (lo + hi) >> 1;
        if (offset < functions[mid].start) hi = mid - 1;
        else if (offset >= functions[mid].end) lo = mid + 1;
        else return mid;
    }
    return -1;
}

function describeWasm(index) {
    if (!named || index < 0) return { name: `wasm-function #${index}`, category: "wasm (unnamed)" };
    const { file, symbol } = symbols[index];
    const ilc = /[\\/]native[\\/][^\\/]+\.(\d+\.)?o$/.test(file) && !/packages[\\/]/.test(file);
    if (!ilc) {
        const library = file.replace(/\(.*$/, "").split(/[\\/]/).pop().replace(/\.(a|o)$/, "");
        const gc = library === "libPortableRuntime" && /^_ZN(3WKS|3SVR|6GCHeap|7gc_heap|8GCConfig|10GCToEEInterface|12GCHandleManager|16GCHandleStore|6Ref_)/.test(symbol);
        return { name: symbol, category: `native: ${gc ? "GC" : library}` };
    }
    if (/__cctor$|___cctor$/.test(symbol)) return { name: symbol, category: "managed: class constructors" };
    for (const { name, prefix } of assemblies) {
        if (symbol.startsWith(prefix)) {
            const type = symbol.slice(prefix.length).split("__")[0].replace(/<.*$/, "");
            const parts = type.split("_").filter(Boolean);
            return { name: symbol, category: `managed: ${name}${parts.length > 1 ? ": " + parts.slice(0, -1).join(".") : ""}` };
        }
    }
    return { name: symbol, category: "managed: (other)" };
}

// ---- Serving and driving Chrome ----

const contentTypes = { ".html": "text/html", ".js": "text/javascript", ".mjs": "text/javascript", ".json": "application/json", ".wasm": "application/wasm", ".css": "text/css" };
const server = createServer(async (request, response) => {
    const path = normalize(decodeURIComponent(new URL(request.url, "http://localhost").pathname));
    if (path.endsWith("__blank")) { response.writeHead(200, { "Content-Type": "text/html" }); response.end("<!DOCTYPE html>"); return; }
    try {
        const file = path.endsWith("\\") || path.endsWith("/") ? join(path, "index.html") : path;
        const content = await readFile(join(args.root, file));
        // "--warm n" measures a repeat visit, which may take the files, and the module's compiled code, from Chrome's caches.
        response.writeHead(200, { "Content-Type": contentTypes[extname(file)] ?? "application/octet-stream", "Cache-Control": warm ? "max-age=3600" : "no-store" });
        response.end(content);
    } catch {
        response.writeHead(404);
        response.end();
    }
});
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
const origin = `http://127.0.0.1:${server.address().port}`;

function findChrome() {
    if (process.env.CHROME_PATH) return process.env.CHROME_PATH;
    const candidates = process.platform === "win32"
        ? [process.env.PROGRAMFILES, process.env["PROGRAMFILES(X86)"], process.env.LOCALAPPDATA].filter(Boolean).map(dir => join(dir, "Google", "Chrome", "Application", "chrome.exe"))
        : ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser"].flatMap(name => process.env.PATH.split(delimiter).map(dir => join(dir, name)))
            .concat("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome");
    const chrome = candidates.find(existsSync);
    if (!chrome) throw new Error("Chrome not found, set CHROME_PATH");
    return chrome;
}

async function profileOnce() {
    const profileDir = await mkdtemp(join(tmpdir(), "profile-startup-"));
    const flags = ["--headless=new", "--remote-debugging-port=0", `--user-data-dir=${profileDir}`, "--no-first-run", "--no-sandbox", "--disable-gpu",
        "--disable-extensions", "--disable-background-networking", "about:blank"];
    if (args["js-flags"]) flags.unshift(`--js-flags=${args["js-flags"]}`);
    const chrome = spawn(findChrome(), flags, { stdio: ["ignore", "ignore", "pipe"] });
    const endpoint = await new Promise((resolve, reject) => {
        let output = "";
        chrome.stderr.on("data", data => { output += data; const m = output.match(/DevTools listening on (ws:\S+)/); if (m) resolve(m[1]); });
        chrome.on("error", reject);
    });
    const socket = new WebSocket(endpoint);
    await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });
    let lastId = 0;
    const pending = new Map();
    const trace = [];
    let traceDone;
    const traceComplete = new Promise(resolve => traceDone = resolve);
    socket.onmessage = event => {
        const message = JSON.parse(event.data);
        if (message.id) {
            const { resolve, reject } = pending.get(message.id);
            pending.delete(message.id);
            message.error ? reject(new Error(message.error.message)) : resolve(message.result);
        } else if (message.method === "Tracing.dataCollected") {
            trace.push(...message.params.value);
        } else if (message.method === "Tracing.tracingComplete") {
            traceDone();
        }
    };
    const send = (method, params = {}, sessionId = undefined) => {
        const id = ++lastId;
        socket.send(JSON.stringify({ id, method, params, sessionId }));
        return new Promise((resolve, reject) => pending.set(id, { resolve, reject }));
    };

    // A blank page of the same origin first, so that the navigation stays in the renderer being profiled.
    const { targetId } = await send("Target.createTarget", { url: `${origin}/__blank` });
    const { sessionId } = await send("Target.attachToTarget", { targetId, flatten: true });
    await send("Runtime.enable", {}, sessionId);
    const evaluate = async expression => (await send("Runtime.evaluate", { expression, returnByValue: true }, sessionId)).result.value;
    while (await evaluate("document.readyState") !== "complete") await new Promise(r => setTimeout(r, 20));
    await send("Page.enable", {}, sessionId);
    const waitReady = async () => {
        const started = Date.now();
        let ready = false;
        while (!ready && Date.now() - started < 120_000) {
            try { ready = await evaluate(args.ready); } catch { }
            if (!ready) await new Promise(r => setTimeout(r, 5));
        }
        return ready;
    };
    for (let i = 0; i < warm; i++) {
        await send("Page.navigate", { url: `${origin}/${args.page ?? ""}` }, sessionId);
        if (!await waitReady()) throw new Error("the page did not become ready");
        await new Promise(r => setTimeout(r, 3000));
        await send("Page.navigate", { url: `${origin}/__blank` }, sessionId);
        while (await evaluate("document.readyState") !== "complete") await new Promise(r => setTimeout(r, 20));
    }

    if (profiling) await send("Tracing.start", { traceConfig: { includedCategories: ["v8.wasm", "disabled-by-default-v8.wasm.detailed", "devtools.timeline", "blink.user_timing", "v8"] }, transferMode: "ReportEvents" });
    if (profiling) await send("Profiler.enable", {}, sessionId);
    if (profiling) await send("Profiler.setSamplingInterval", { interval }, sessionId);
    if (profiling) await send("Profiler.start", {}, sessionId);
    const navigated = await send("Page.navigate", { url: `${origin}/${args.page ?? ""}` }, sessionId);
    if (navigated.errorText) console.log(`navigation: ${navigated.errorText}`);
    const ready = await waitReady();
    if (!ready) console.log(await evaluate("location.href + ' ' + document.body?.innerHTML?.slice(0, 500)").catch(e => e.message));
    const pageTimes = await evaluate(`JSON.stringify({ now: performance.now(), timeOrigin: performance.timeOrigin,
        resources: performance.getEntriesByType("resource").map(e => ({ name: e.name, start: e.startTime, end: e.responseEnd, size: e.encodedBodySize })) })`);
    const { profile } = profiling ? await send("Profiler.stop", {}, sessionId) : { profile: { nodes: [], samples: [], timeDeltas: [], startTime: 0 } };
    if (profiling) { await send("Tracing.end"); await traceComplete; }
    await send("Browser.close").catch(() => chrome.kill());
    await new Promise(resolve => chrome.once("exit", resolve));
    await rm(profileDir, { recursive: true, force: true, maxRetries: 10 }).catch(() => { });
    if (!ready) throw new Error("the page did not become ready");
    return { profile, trace, page: JSON.parse(pageTimes) };
}

// ---- Analysis of one run ----

function analyze({ profile, trace, page }) {
    // The page's clock: navigation start is performance.timeOrigin; trace and profile timestamps are microseconds of
    // the monotonic clock, anchored here by the renderer's navigationStart mark.
    const navigation = trace.filter(e => e.name === "navigationStart" && e.args?.data?.documentLoaderURL?.startsWith(origin) && !e.args.data.documentLoaderURL.endsWith("__blank")).pop();
    const navStart = navigation ? navigation.ts : profile.startTime;
    const ms = us => (us - navStart) / 1000;
    const result = { readyMs: page.now };

    const wasm = page.resources.filter(r => r.name.endsWith(".wasm"));
    result.download = wasm.map(r => ({ file: r.name.split("/").pop(), startMs: r.start, endMs: r.end, bytes: r.size }));
    const js = page.resources.filter(r => /\.m?js$/.test(r.name));
    result.jsDownloadEndMs = Math.max(0, ...js.map(r => r.end));

    // Compilation: V8's wasm events, grouped by name.
    const compile = {};
    for (const e of trace.filter(e => (e.cat ?? "").includes("wasm") && e.ph === "X")) {
        const c = compile[e.name] ??= { count: 0, totalMs: 0, firstMs: Infinity, lastMs: -Infinity };
        c.count++; c.totalMs += e.dur / 1000; c.firstMs = Math.min(c.firstMs, ms(e.ts)); c.lastMs = Math.max(c.lastMs, ms(e.ts + e.dur));
    }
    result.compile = compile;

    // The functions compiled lazily (on their first call) before the page was ready: count, body size and the
    // time of the baseline compiler, per category (assembly or native library), per body size, and per function.
    const lazy = trace.filter(e => e.name === "wasm.CompileBaseline" && e.args?.funcIndex !== undefined && ms(e.ts) <= page.now);
    result.lazyCount = {}; result.lazyKiB = {}; result.lazyMs = {}; result.lazyBySize = {}; result.lazyFunctions = {};
    for (const e of lazy) {
        const d = describeWasm(e.args.funcIndex - functions.imported);
        const category = d.category.split(": ").slice(0, 2).join(": ");
        const size = e.args.bodySize ?? 0;
        result.lazyCount[category] = (result.lazyCount[category] ?? 0) + 1;
        result.lazyKiB[category] = (result.lazyKiB[category] ?? 0) + size / 1024;
        result.lazyMs[category] = (result.lazyMs[category] ?? 0) + e.dur / 1000;
        const bucket = size <= 16 ? "<= 16 bytes" : size <= 64 ? "17-64 bytes" : size <= 256 ? "65-256 bytes" : size <= 1024 ? "257-1024 bytes" : size <= 4096 ? "1-4 KiB" : "> 4 KiB";
        result.lazyBySize[bucket] = (result.lazyBySize[bucket] ?? 0) + 1;
        result.lazyFunctions[`${d.name} (${size} bytes)`] = e.dur / 1000;
    }
    if (args["dump-lazy"]) {
        writeFileSync(args["dump-lazy"], lazy.map(e => `${e.args.funcIndex - functions.imported}\t${e.args.bodySize}\t${(e.dur / 1000).toFixed(3)}\t${describeWasm(e.args.funcIndex - functions.imported).name}`).join("\n"));
    }

    // Main thread CPU: self time per category, inclusive time per wasm function and per JS function.
    const nodes = new Map(profile.nodes.map(n => [n.id, n]));
    for (const n of profile.nodes) for (const c of n.children ?? []) nodes.get(c).parent = n.id;
    const describe = new Map();
    const describeNode = n => {
        if (describe.has(n.id)) return describe.get(n.id);
        const f = n.callFrame;
        let d;
        const index = /^(?:wasm-function\[|\$func)(\d+)\]?$/.exec(f.functionName);
        if (index) d = describeWasm(Number(index[1]) - functions.imported);
        else if (f.url.startsWith("wasm://") || f.url.endsWith(".wasm")) d = describeWasm(functionAt(f.columnNumber));
        else if (f.url) d = { name: `${f.functionName || "(anonymous)"} ${f.url.split("/").pop()}`, category: `js: ${f.url.split("/").pop().split("?")[0]}` };
        else d = { name: f.functionName, category: f.functionName };
        describe.set(n.id, d);
        return d;
    };
    const self = {}, inclusive = {}, inclusiveCategory = {}, focusCallees = {}, focusCallers = {}, focusLeaves = {};
    let t = profile.startTime, sampled = 0;
    const readyUs = navStart + page.now * 1000;
    profile.samples.forEach((id, i) => {
        t += profile.timeDeltas[i];
        const dt = (profile.timeDeltas[i + 1] ?? interval) / 1000;
        if (t < navStart || t > readyUs) return;
        sampled += dt;
        let n = nodes.get(id);
        const leaf = describeNode(n);
        self[leaf.category] = (self[leaf.category] ?? 0) + dt;
        if (args.focus) {
            // Below the first frame (from the root) that matches the focus: the time per caller, per direct callee,
            // and per leaf.
            const stack = [];
            for (let m = n; m; m = nodes.get(m.parent)) stack.unshift(m);
            const at = stack.findIndex(m => describeNode(m).name.includes(args.focus));
            if (at >= 0) {
                result.focusMs = (result.focusMs ?? 0) + dt;
                const callee = stack[at + 1] ? describeNode(stack[at + 1]).name : "(self)";
                focusCallees[callee] = (focusCallees[callee] ?? 0) + dt;
                // "--depth n": the chain of n frames above the focus, nearest first.
                const caller = at > 0 ? stack.slice(Math.max(0, at - Number(args.depth ?? 1)), at).reverse().map(m => describeNode(m).name).join("\n      < ") : "(root)";
                focusCallers[caller] = (focusCallers[caller] ?? 0) + dt;
                focusLeaves[leaf.name] = (focusLeaves[leaf.name] ?? 0) + dt;
            }
        }
        const seen = new Set(), seenCategory = new Set();
        for (; n; n = nodes.get(n.parent)) {
            const d = describeNode(n);
            if (!seen.has(d.name)) { seen.add(d.name); inclusive[d.name] = (inclusive[d.name] ?? 0) + dt; }
            if (!seenCategory.has(d.category)) { seenCategory.add(d.category); inclusiveCategory[d.category] = (inclusiveCategory[d.category] ?? 0) + dt; }
        }
    });
    result.sampledMs = sampled;
    result.self = self;
    result.inclusive = inclusive;
    result.inclusiveCategory = inclusiveCategory;
    result.focusCallees = focusCallees;
    result.focusCallers = focusCallers;
    result.focusLeaves = focusLeaves;
    return result;
}

// ---- Runs ----

const median = values => { const s = [...values].sort((a, b) => a - b); return s[s.length >> 1]; };
const results = [];
for (let i = 0; i < runs; i++) {
    const r = analyze(await profileOnce());
    console.log(`run ${i + 1}: ready at ${r.readyMs.toFixed(0)} ms, module downloaded at ${r.download.map(d => d.endMs.toFixed(0)).join("/")} ms`);
    results.push(r);
}
server.close();

const med = f => median(results.map(f));
console.log(`\nMedian of ${runs} runs${args["js-flags"] ? ` (--js-flags=${args["js-flags"]})` : ""}: ready at ${med(r => r.readyMs).toFixed(0)} ms`);
console.log(`  JS files downloaded by ${med(r => r.jsDownloadEndMs).toFixed(0)} ms; module ${results[0].download.map(d => `${d.file} ${(d.bytes / 1024).toFixed(0)} KiB`).join(", ")} downloaded ${med(r => r.download[0]?.startMs ?? 0).toFixed(0)}-${med(r => r.download[0]?.endMs ?? 0).toFixed(0)} ms`);
console.log("\nWasm compilation (trace events, all threads): name, count, total ms, first start - last end (ms after navigation)");
const compileNames = [...new Set(results.flatMap(r => Object.keys(r.compile)))];
for (const name of compileNames.sort((a, b) => med(r => r.compile[b]?.totalMs ?? 0) - med(r => r.compile[a]?.totalMs ?? 0))) {
    console.log(`  ${name.padEnd(48)} ${String(med(r => r.compile[name]?.count ?? 0)).padStart(6)} ${med(r => r.compile[name]?.totalMs ?? 0).toFixed(1).padStart(9)}   ${med(r => r.compile[name]?.firstMs ?? 0).toFixed(0)}-${med(r => r.compile[name]?.lastMs ?? 0).toFixed(0)}`);
}
const table = (title, key, limit) => {
    console.log(`\n${title}`);
    const names = [...new Set(results.flatMap(r => Object.keys(r[key])))];
    for (const name of names.sort((a, b) => med(r => r[key][b] ?? 0) - med(r => r[key][a] ?? 0)).slice(0, limit)) {
        console.log(`  ${med(r => r[key][name] ?? 0).toFixed(1).padStart(8)}  ${name.split("\n").map(line => line.length > 150 ? line.slice(0, 150) + "..." : line).join("\n")}`);
    }
};
console.log(`\nFunctions compiled lazily before ready: ${med(r => Object.values(r.lazyCount).reduce((a, b) => a + b, 0))}`);
table("Per category, count:", "lazyCount", top);
table("Per category, body KiB:", "lazyKiB", top);
table("Per category, baseline compile ms:", "lazyMs", top);
table("Per body size, count:", "lazyBySize", 10);
table("Slowest to compile (ms):", "lazyFunctions", top);
console.log(`\nMain thread, navigation to ready: ${med(r => r.sampledMs).toFixed(0)} ms sampled`);
table("Self time by category (ms):", "self", top);
table("Inclusive time by category (ms):", "inclusiveCategory", top);
table("Inclusive time by function (ms):", "inclusive", top * 2);
if (args.focus) {
    console.log(`
Below "${args.focus}": ${med(r => r.focusMs ?? 0).toFixed(1)} ms`);
    table("Callers (ms):", "focusCallers", top);
    table("Direct callees (ms):", "focusCallees", top);
    table("Leaves (ms):", "focusLeaves", top);
}
