// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Serves the published application and drives it in a headless Chrome, through the DevTools protocol:
// the page must render, a click must update the counter and the fetched JSON must show up, and the Blazor
// features of the other pages (JavaScript interop, forms, route and query parameters, cascading values,
// generic components, JavaScript initializers) must work.
// Set "CHROME_PATH" if Chrome is not found.

import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { delimiter, extname, join, normalize } from "node:path";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("./wwwroot", import.meta.url));
const contentTypes = { ".html": "text/html", ".js": "text/javascript", ".json": "application/json", ".wasm": "application/wasm" };

const server = createServer(async (request, response) => {
    let path = normalize(decodeURIComponent(new URL(request.url, "http://localhost").pathname));
    // The routes of the application are all served by its page.
    if (!extname(path)) {
        path = "index.html";
    }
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
    await send("Page.navigate", { url }, sessionId);
    await waitFor("the home page", `${textOf("h1")} === 'Hello, Blazor!'`);

    await click('a[href="counter"]');
    await waitFor("the counter page", `${textOf("p[role=status]")} === 'Current count: 0'`);
    await click("button");
    await waitFor("the first click", `${textOf("p[role=status]")} === 'Current count: 1'`);
    await click("button");
    await waitFor("the second click", `${textOf("p[role=status]")} === 'Current count: 2'`);

    await click('a[href="weather"]');
    await waitFor("the fetched forecasts", "document.querySelectorAll('tbody tr').length === 3");
    await waitFor("the forecast content", `${textOf("tbody tr")}.includes('Freezing')`);

    // JavaScript interop in both directions, with static, instance and generic calls.
    await click('a[href="interop"]');
    await waitFor("the .NET to JavaScript calls", `${textOf("#add")} === 'add=5' && ${textOf("#generic")} === 'items=item0,item1,item2'`);
    await waitFor("the JavaScript to .NET static calls", `${textOf("#from-js-static")} === 'static=42/abab'`);
    await waitFor("the JavaScript to .NET instance calls", `${textOf("#from-js-instance")} === 'instance=x:2'`);

    // A form with validation: an invalid submit shows the messages, a valid one the model.
    await click('a[href="forms"]');
    await waitFor("the form page", `${textOf("h1")} === 'Forms'`);
    await click("button[type=submit]");
    await waitFor("the validation messages", `${textOf("#result")} === 'invalid' && document.body.innerText.includes('The name is required.') && document.body.innerText.includes('The age is out of range.')`);
    await evaluate(`(() => {
        for (const [selector, value] of [['#name', 'Ada'], ['#age', '36']]) {
            const input = document.querySelector(selector);
            input.value = value;
            input.dispatchEvent(new Event('change', { bubbles: true }));
        }
    })()`);
    await click("button[type=submit]");
    await waitFor("the valid submit", `${textOf("#result")} === 'valid:Ada:36'`);

    // A route parameter, a query string parameter, a cascading value and a generic component.
    await click('a[href="route/7?name=query"]');
    await waitFor("the route, the query string, the cascading value and the generic components",
        "JSON.stringify([...document.querySelectorAll('p.box')].map(p => p.textContent)) === JSON.stringify(['7:Int32:dark', 'query:String:dark'])");

    // Satellite assemblies.
    await click('a[href="localized"]');
    await waitFor("the satellite resources", `${textOf("#default-culture")} === 'en=Hello' && ${textOf("#french-culture")} === 'fr=Bonjour'`);

    // The service worker of the PWA template is published with its assets manifest.
    const manifest = await fetch(new URL("service-worker-assets.js", url));
    if (!manifest.ok || !(await manifest.text()).includes("BlazorSmokeTest")) {
        throw new Error("The assets manifest of the service worker is missing");
    }
    console.log("OK: the service worker assets manifest")

    // The JavaScript initializer of the application ran around the start.
    await waitFor("the JavaScript initializer", "JSON.stringify(window.initializerEvents) === JSON.stringify(['before', 'after'])");

    console.log("PASSED");
    exitCode = 100;
} catch (error) {
    console.log(`FAILED: ${error.message}`);
} finally {
    const exited = new Promise(resolve => chrome.once("exit", resolve));
    await send("Browser.close").catch(() => chrome.kill());
    await exited;
    await rm(profile, { recursive: true, force: true, maxRetries: 10 }).catch(() => { });
    server.close();
}
process.exit(exitCode);
