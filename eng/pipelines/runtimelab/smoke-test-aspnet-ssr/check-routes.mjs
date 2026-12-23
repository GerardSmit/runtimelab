// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The requests that "run-in-node.mjs" and "run-in-workerd.mjs" send to the application on the server of the JS host,
// and what the responses must be. "send" takes a path and the options of fetch, and returns the Response. Over a network, chunks that are
// flushed close together can arrive as one, so only a direct call ("exactChunks") checks each of them.
export async function checkRoutes(send, { exactChunks = false } = {}) {
    let ok = true;
    const fail = message => { console.log(`Failed: ${message}`); ok = false; };

    // Reads the body chunk by chunk, as it arrives.
    async function request(path, init) {
        const response = await send(path, init);
        const chunks = [];
        if (response.body) {
            const reader = response.body.getReader();
            const decoder = new TextDecoder();
            for (let result; !(result = await reader.read()).done;) chunks.push(decoder.decode(result.value));
        }
        return { status: response.status, headers: response.headers, chunks, text: chunks.join("") };
    }

    const hello = await request("/hello/world");
    console.log(`/hello/world: ${hello.status} ${hello.text}`);
    if (hello.status !== 200
        || !hello.headers.get("content-type")?.startsWith("text/html")
        || !hello.text.includes("<nav>layout nav</nav>")
        || !hello.text.includes("<h1>Hello, world</h1>")
        || !hello.text.includes("<li>gamma &lt;b&gt; &amp; escaped &lt;9&gt;</li>")) fail("the page /hello/world");

    // Streaming rendering: the "Loading..." markup is flushed before the page finishes.
    const slow = await request("/slow");
    console.log(`/slow: ${slow.status} in ${slow.chunks.length} chunks`);
    if (slow.status !== 200 || !slow.chunks[0]?.includes("Loading...") || !slow.text.includes("Delay finished")
        || (exactChunks && slow.chunks[0].includes("Delay finished"))) fail(`the streamed page /slow: ${JSON.stringify(slow.chunks)}`);

    const missing = await request("/missing");
    if (missing.status !== 404) fail(`/missing returned ${missing.status}`);

    const api = await request("/api/hello");
    if (api.status !== 200 || api.text !== "Hello from a minimal API") fail(`/api/hello returned ${api.status} ${api.text}`);

    const echo = await request("/api/echo", { method: "POST", headers: { "Content-Type": "text/plain" }, body: "a request body" });
    if (echo.status !== 200 || echo.text !== "POST text/plain A REQUEST BODY" || echo.headers.get("x-echo-length") !== "14") {
        fail(`/api/echo returned ${echo.status} ${echo.text}`);
    }

    const chunks = await request("/api/chunks");
    console.log(`/api/chunks: ${JSON.stringify(chunks.chunks)}`);
    if (chunks.status !== 200 || chunks.text !== "chunk 0\nchunk 1\nchunk 2\n"
        || (exactChunks ? chunks.chunks.length !== 3 : chunks.chunks.length < 2)) fail("the chunks of /api/chunks");

    // A form is accepted with the antiforgery token of its page, and refused without it, with a changed one, or without the
    // cookie that belongs to it. The default services protect the tokens.
    const form = await request("/form");
    const token = /name="__RequestVerificationToken" value="([^"]+)"/.exec(form.text)?.[1] ?? "";
    const cookie = form.headers.get("set-cookie")?.split(";")[0] ?? "";
    // Not the last character, which has unused bits.
    const changedToken = token.slice(0, 40) + (token[40] === "A" ? "B" : "A") + token.slice(41);
    if (form.status !== 200 || token.length < 100 || !cookie) fail(`/form returned ${form.status} ${form.text}, cookie "${cookie}"`);
    for (const [what, sentToken, sentCookie, status] of [
        ["its token", token, cookie, 200], ["a changed token", changedToken, cookie, 400], ["no token", undefined, cookie, 400], ["no cookie", token, undefined, 400]]) {
        const body = new URLSearchParams({ _handler: "message", text: "some text" });
        if (sentToken) body.set("__RequestVerificationToken", sentToken);
        const headers = { "Content-Type": "application/x-www-form-urlencoded" };
        if (sentCookie) headers.Cookie = sentCookie;
        const response = await request("/form", { method: "POST", headers, body: body.toString() });
        console.log(`/form with ${what}: ${response.status}`);
        if (response.status !== status || response.text.includes("<h1>Got some text</h1>") !== (status === 200)) fail(`/form with ${what} returned ${response.status} ${response.text}`);
    }

    // An endpoint that throws before the response starts gets an empty 500.
    const failed = await request("/api/fail");
    if (failed.status !== 500 || failed.text !== "") fail(`/api/fail returned ${failed.status} ${failed.text}`);

    return ok;
}
