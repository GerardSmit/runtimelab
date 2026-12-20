// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The same Worker in plain JS: the baseline of the .NET builds. "/__stats" is only in the .NET app.
let requests = 0;

function compute(body) {
    const items = JSON.parse(body);
    const groups = new Map();
    for (const item of items) {
        let group = groups.get(item.tag);
        if (group === undefined) groups.set(item.tag, group = []);
        group.push(item);
    }
    const tags = [...groups].map(([tag, group]) => ({
        tag,
        count: group.length,
        total: Math.round(group.reduce((sum, item) => sum + item.price * item.quantity, 0) * 100) / 100,
        names: group.map(item => item.name).sort().slice(0, 3).map(name => name.toUpperCase()).join(","),
    })).sort((a, b) => b.total - a.total || (a.tag < b.tag ? -1 : 1));
    let longest = "";
    for (const item of items) if (item.name.length > longest.length) longest = item.name;
    return JSON.stringify({ items: items.length, tags, longest: longest.replaceAll("-", " ").trim() });
}

export default {
    async fetch(request) {
        requests++;
        const path = new URL(request.url).pathname;
        switch (path) {
            case "/plaintext": return new Response("Hello, World!", { headers: { "content-type": "text/plain" } });
            case "/json": return Response.json({ text: "Hello, World!", count: requests });
            case "/compute": return new Response(compute(await request.text()), { headers: { "content-type": "application/json" } });
            default: return new Response("Not found", { status: 404 });
        }
    }
};
