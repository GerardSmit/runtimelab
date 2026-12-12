// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs the console application in a headless Chrome, through the DevTools protocol: serves the published
// files, opens the page Emscripten generated for the application (SmokeTest, SmokeTestJspi) and prints its console until the
// application prints "PASSED" or "FAILED". Node and Chrome differ in what the JS of the application may
// do with the memory of the module, e.g. Chrome's getRandomValues rejects views of a resizable buffer.
// Set "CHROME_PATH" if Chrome is not found.

import { spawn } from "node:child_process";
import { existsSync, readdirSync } from "node:fs";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { delimiter, extname, join, normalize } from "node:path";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL(".", import.meta.url));
// The page Emscripten generated for the application, the only HTML file it publishes.
const entry = readdirSync(root).find(name => name.endsWith(".html"));
const contentTypes = { ".html": "text/html", ".js": "text/javascript", ".mjs": "text/javascript", ".json": "application/json", ".wasm": "application/wasm" };

const server = createServer(async (request, response) => {
    const path = normalize(decodeURIComponent(new URL(request.url, "http://localhost").pathname));
    try {
        const content = await readFile(join(root, path));
        response.writeHead(200, { "Content-Type": contentTypes[extname(path)] ?? "application/octet-stream" });
        response.end(content);
    } catch {
        response.writeHead(404);
        response.end();
    }
});
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
const url = `http://127.0.0.1:${server.address().port}/${entry}`;

function findChrome() {
    if (process.env.CHROME_PATH) {
        return process.env.CHROME_PATH;
    }
    const candidates = process.platform === "win32"
        ? [process.env.PROGRAMFILES, process.env["PROGRAMFILES(X86)"], process.env.LOCALAPPDATA]
            .filter(Boolean).map(dir => join(dir, "Google", "Chrome", "Application", "chrome.exe"))
        : ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser"]
            .flatMap(name => process.env.PATH.split(delimiter).map(dir => join(dir, name)))
            .concat("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome");
    const chrome = candidates.find(existsSync);
    if (!chrome) {
        throw new Error("Chrome not found, set CHROME_PATH");
    }
    return chrome;
}

const profile = await mkdtemp(join(tmpdir(), "smoke-test-"));
const chrome = spawn(findChrome(), [
    "--headless=new", "--remote-debugging-port=0", `--user-data-dir=${profile}`,
    "--no-first-run", "--no-sandbox", "--disable-gpu", "about:blank",
], { stdio: ["ignore", "ignore", "pipe"] });

const endpoint = await new Promise((resolve, reject) => {
    let output = "";
    chrome.stderr.on("data", data => {
        output += data;
        const match = output.match(/DevTools listening on (ws:\S+)/);
        if (match) {
            resolve(match[1]);
        }
    });
    chrome.on("error", reject);
});

const socket = new WebSocket(endpoint);
await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });

let lastId = 0;
const pending = new Map();
let finish;
const finished = new Promise(resolve => finish = resolve);
socket.onmessage = event => {
    const message = JSON.parse(event.data);
    if (message.id) {
        const { resolve, reject } = pending.get(message.id);
        pending.delete(message.id);
        message.error ? reject(new Error(message.error.message)) : resolve(message.result);
    } else if (message.method === "Runtime.consoleAPICalled") {
        const text = message.params.args.map(arg => arg.value ?? arg.description).join(" ");
        console.log(text);
        if (text.includes("PASSED")) finish(100);
        if (text.includes("FAILED")) finish(1);
    } else if (message.method === "Runtime.exceptionThrown") {
        const details = message.params.exceptionDetails;
        console.log(`[exception] ${details.exception?.description ?? details.text}`);
        finish(1);
    }
};

function send(method, params = {}, sessionId = undefined) {
    const id = ++lastId;
    socket.send(JSON.stringify({ id, method, params, sessionId }));
    return new Promise((resolve, reject) => pending.set(id, { resolve, reject }));
}

const { targetId } = await send("Target.createTarget", { url: "about:blank" });
const { sessionId } = await send("Target.attachToTarget", { targetId, flatten: true });
await send("Runtime.enable", {}, sessionId);
await send("Page.navigate", { url }, sessionId);

const timeout = setTimeout(() => { console.log("FAILED: timed out"); finish(1); }, 180_000);
const exitCode = await finished;
clearTimeout(timeout);
const exited = new Promise(resolve => chrome.once("exit", resolve));
await send("Browser.close").catch(() => chrome.kill());
await exited;
await rm(profile, { recursive: true, force: true, maxRetries: 10 }).catch(() => { });
server.close();
process.exit(exitCode);
