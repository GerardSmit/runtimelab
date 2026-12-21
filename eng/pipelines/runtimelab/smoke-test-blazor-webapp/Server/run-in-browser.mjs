// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Tests the client project of a Blazor Web App: starts the server, which prerenders the page and serves the
// client compiled by NativeAOT-LLVM, and drives it in a headless Chrome through the DevTools protocol. The HTML
// that the server sends must have the prerendered component, and the page must then become interactive in
// WebAssembly: the component renders again on the client and a click updates it.
// "BLAZOR_WEBAPP_DOTNET" is the "dotnet" that runs the server.
// Set "CHROME_PATH" if Chrome is not found.

import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { delimiter, join } from "node:path";
import { fileURLToPath } from "node:url";
import { brotliCompressSync } from "node:zlib";

const root = fileURLToPath(new URL("./wwwroot", import.meta.url));

const server = spawn(process.env.BLAZOR_WEBAPP_DOTNET ?? "dotnet", ["BlazorWebAppServer.dll"], {
    env: { ...process.env, ASPNETCORE_URLS: "http://127.0.0.1:0", ASPNETCORE_ENVIRONMENT: "Production" },
    // The server finds its static web assets relative to its working directory.
    cwd: fileURLToPath(new URL(".", import.meta.url)),
    stdio: ["ignore", "pipe", "pipe"],
});
let serverOutput = "";
const url = await new Promise((resolve, reject) => {
    const onData = data => {
        serverOutput += data;
        const match = serverOutput.match(/LISTENING (http:\S+)/);
        if (match) {
            resolve(match[1].replace(/\/?$/, "/"));
        }
    };
    server.stdout.on("data", onData);
    server.stderr.on("data", onData);
    server.on("error", reject);
    server.on("exit", code => reject(new Error(`The server exited with ${code}: ${serverOutput}`)));
});
console.log(`The server listens on ${url}`);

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

const profile = await mkdtemp(join(tmpdir(), "blazor-smoke-test-"));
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
    chrome.on("exit", () => reject(new Error(`Chrome exited:\n${output}`)));
});

const socket = new WebSocket(endpoint);
await new Promise((resolve, reject) => {
    socket.onopen = resolve;
    socket.onerror = reject;
});

let lastId = 0;
const pending = new Map();
socket.onmessage = event => {
    const message = JSON.parse(event.data);
    if (message.id) {
        const { resolve, reject } = pending.get(message.id);
        pending.delete(message.id);
        message.error ? reject(new Error(message.error.message)) : resolve(message.result);
    } else if (message.method === "Runtime.consoleAPICalled") {
        console.log(`[browser] ${message.params.args.map(arg => arg.value ?? arg.description).join(" ")}`);
    } else if (message.method === "Runtime.exceptionThrown") {
        const details = message.params.exceptionDetails;
        console.log(`[browser] ${details.exception?.description ?? details.text}`);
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

async function evaluate(expression) {
    const { result } = await send("Runtime.evaluate", { expression, returnByValue: true }, sessionId);
    return result.value;
}

async function waitFor(description, expression) {
    const deadline = Date.now() + 60_000;
    while (!await evaluate(expression)) {
        if (Date.now() > deadline) {
            console.log(await evaluate("document.body.innerHTML"));
            throw new Error(`Timed out waiting for ${description}`);
        }
        await new Promise(resolve => setTimeout(resolve, 100));
    }
    console.log(`OK: ${description}`);
}

const click = selector => evaluate(`document.querySelector('${selector}').click()`);
const textOf = selector => `document.querySelector('${selector}')?.textContent`;

let exitCode = 1;
try {
    // The server prerenders the page: the response, before any WebAssembly runs, has the component rendered.
    const home = await (await fetch(url)).text();
    if (!home.includes("<h1>Hello, Web App!</h1>")) {
        throw new Error(`The home page is not rendered by the server: ${home}`);
    }
    console.log("OK: the home page rendered by the server");

    const prerendered = await fetch(new URL("counter", url));
    const html = await prerendered.text();
    if (!prerendered.ok || !html.includes("Current count: 0") || !html.includes("Rendered on: server") || !html.includes("<!--Blazor:")) {
        throw new Error(`The counter page is not prerendered (status ${prerendered.status}): ${html}`);
    }
    console.log("OK: the prerendered HTML of the counter page");

    // The page becomes interactive: the component renders again in WebAssembly, and handles clicks.
    await send("Page.navigate", { url: new URL("counter", url).href }, sessionId);
    await waitFor("the prerendered counter page", `${textOf("p[role=status]")} === 'Current count: 0'`);
    await waitFor("the component rendered in WebAssembly", `${textOf("#runtime")} === 'Rendered on: wasm'`);
    await click("button");
    await waitFor("the first click", `${textOf("p[role=status]")} === 'Current count: 1'`);
    await click("button");
    await waitFor("the second click", `${textOf("p[role=status]")} === 'Current count: 2'`);

    // The module of the client came from the server, and is the one to report the size of.
    const module = (await evaluate("performance.getEntriesByType('resource').map(entry => new URL(entry.name).pathname)"))
        .find(path => /dotnet\.native(\.[^/]*)?\.wasm$/.test(path));
    if (!module) {
        throw new Error("The page did not load the WebAssembly module of the client");
    }
    const wasm = await readFile(join(root, module));
    console.log(`The client module ${module}: ${wasm.length} bytes, ${brotliCompressSync(wasm).length} bytes with brotli`);

    console.log("PASSED");
    exitCode = 100;
} catch (error) {
    console.log(`FAILED: ${error.message}`);
    console.log(serverOutput);
} finally {
    const exited = new Promise(resolve => chrome.once("exit", resolve));
    await send("Browser.close").catch(() => chrome.kill());
    await exited;
    await rm(profile, { recursive: true, force: true, maxRetries: 10 }).catch(() => { });
    server.removeAllListeners("exit");
    server.kill();
}
process.exit(exitCode);
