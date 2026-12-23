// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Starts the application in Node.js on the server of the JS host, serves it with the "http" module of Node.js, and
// drives its interactive page in a headless Chrome, through the DevTools protocol: the page is prerendered, becomes
// interactive once its circuit is connected (the SignalR hub of Blazor, over long polling), and each click is an
// event that the circuit handles and answers with a render batch that updates the page.
// Set "CHROME_PATH" if Chrome is not found.

import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { delimiter, join } from "node:path";
import { fileURLToPath } from "node:url";
import { dotnet } from "./dotnet.js";
import { createNodeRequestListener, serverAssembly } from "./dotnet.aspnetcore.js";

const { runMain, getAssemblyExports } = await dotnet.withMainAssembly("BlazorServerSmokeTest").create();
await runMain("BlazorServerSmokeTest", []);
const listener = createNodeRequestListener(await getAssemblyExports(serverAssembly));
const blazorWebJs = await readFile(fileURLToPath(new URL("./wwwroot/_framework/blazor.web.js", import.meta.url)));

// blazor.web.js is a static file; the application handles everything else.
const server = createServer((request, response) => {
    if (request.url === "/_framework/blazor.web.js") {
        response.writeHead(200, { "Content-Type": "text/javascript" });
        response.end(blazorWebJs);
        return;
    }
    listener(request, response);
});
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
const url = `http://127.0.0.1:${server.address().port}/`;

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
    // The page is prerendered, with the marker of the interactive component.
    const prerendered = await (await fetch(new URL("counter", url))).text();
    if (!prerendered.includes("Current count: 0") || !prerendered.includes("static") || !prerendered.includes("<!--Blazor:")) {
        throw new Error(`Unexpected prerendered page: ${prerendered}`);
    }
    console.log("OK: the prerendered page");

    const started = performance.now();
    await send("Page.navigate", { url: new URL("counter", url).href }, sessionId);
    await waitFor("the connected circuit", `${textOf("#rendered")} === 'interactive'`);
    console.log(`The circuit was connected ${(performance.now() - started).toFixed(0)} ms after the navigation`);
    for (let count = 1; count <= 3; count++) {
        const clicked = performance.now();
        await click("#increment");
        await waitFor(`click ${count}`, `${textOf("#count")} === 'Current count: ${count}'`);
        console.log(`Click ${count} took ${(performance.now() - clicked).toFixed(0)} ms`);
    }

    console.log("PASSED");
    exitCode = 100;
} catch (error) {
    console.log(`FAILED: ${error.message}`);
} finally {
    // Chrome can close its DevTools socket before it answers Browser.close, so wait for its exit instead, for a while.
    const exited = new Promise(resolve => chrome.once("exit", resolve));
    send("Browser.close").catch(() => { });
    await Promise.race([exited, new Promise(resolve => setTimeout(resolve, 10_000))]);
    chrome.kill();
    await rm(profile, { recursive: true, force: true, maxRetries: 10 }).catch(() => { });
    // The long polling requests of the circuit keep their connections open.
    server.closeAllConnections();
    server.close();
}
process.exit(exitCode);
