// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Opens the published Blazor template in a headless Chrome: node test-release-blazor.mjs <wwwroot> <Chrome>.
// Each page of the template has to work, as a new user opens them: the greeting, the counter and the weather, which fetches JSON.
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { extname, join, normalize } from "node:path";

const [root, chrome] = process.argv.slice(2);
const contentTypes = { ".html": "text/html", ".js": "text/javascript", ".json": "application/json", ".wasm": "application/wasm", ".css": "text/css" };
const server = createServer(async (request, response) => {
    const path = normalize(decodeURIComponent(new URL(request.url, "http://localhost").pathname));
    try {
        const content = await readFile(join(root, extname(path) ? path : "index.html"));
        response.writeHead(200, { "Content-Type": contentTypes[extname(path) || ".html"] ?? "application/octet-stream" }).end(content);
    } catch {
        response.writeHead(404).end();
    }
});
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));

const url = `http://127.0.0.1:${server.address().port}/`;

const profile = await mkdtemp(join(tmpdir(), "naot-release-blazor-"));
const browser = spawn(chrome, ["--headless=new", "--remote-debugging-port=0", `--user-data-dir=${profile}`, "--disable-gpu", "--no-first-run", "--no-sandbox",
    "about:blank"], { stdio: ["ignore", "ignore", "pipe"] });
const endpoint = await new Promise((resolve, reject) => {
    let output = "";
    browser.stderr.on("data", data => {
        output += data;
        const match = output.match(/DevTools listening on (ws:\S+)/);
        if (match) {
            resolve(match[1]);
        }
    });
    browser.on("error", reject);
    browser.on("exit", () => reject(new Error(`Chrome exited:\n${output}`)));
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
const evaluate = async expression => (await send("Runtime.evaluate", { expression, returnByValue: true }, sessionId)).result.value;

const failures = [];
async function check(description, expression) {
    const deadline = Date.now() + 60_000;
    // The template shows this element when an exception is not handled. Its stylesheet hides it, so that has to be there first.
    const failed = "document.readyState === 'complete' && getComputedStyle(document.querySelector('#blazor-error-ui') ?? document.head).display === 'block'";
    while (!await evaluate(expression)) {
        if (Date.now() > deadline || await evaluate(failed)) {
            console.log(`FAILED: ${description}\n${await evaluate("document.body.innerText")}`);
            failures.push(description);
            return;
        }
        await new Promise(resolve => setTimeout(resolve, 100));
    }
    console.log(`OK: ${description}`);
}
const click = selector => evaluate(`document.querySelector('${selector}')?.click()`);
const counter = "document.querySelector('p[role=status]')?.textContent";
const weather = "document.querySelectorAll('tbody tr').length === 5 && document.querySelector('tbody tr').textContent.includes('Freezing')";

try {
    await send("Page.navigate", { url }, sessionId);
    await check("home", "document.querySelector('h1')?.textContent === 'Hello, world!'");
    await click('a[href="counter"]');
    await check("counter", `${counter} === 'Current count: 0'`);
    await click("article button");
    await check("click on the counter", `${counter} === 'Current count: 1'`);
    await click('a[href="weather"]');
    await check("weather", weather);
    await send("Page.navigate", { url: `${url}weather` }, sessionId);
    await check("weather as the first page", weather);
    await send("Page.navigate", { url: `${url}no-such-page` }, sessionId);
    await check("not found", "document.querySelector('h3')?.textContent === 'Not Found'");
} catch (error) {
    console.log(error);
    failures.push(error.message);
} finally {
    const exited = new Promise(resolve => browser.once("exit", resolve));
    await send("Browser.close").catch(() => browser.kill());
    await exited;
    server.close();
    await rm(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 }).catch(() => { });
}
console.log(failures.length ? `FAILED: ${failures.join(", ")}` : "PASSED");
process.exit(failures.length ? 1 : 0);
