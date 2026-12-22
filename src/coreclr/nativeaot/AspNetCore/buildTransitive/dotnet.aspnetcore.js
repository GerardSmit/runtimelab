// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Hands the requests of a JavaScript host to an ASP.NET Core application that runs on the server of
// the package Microsoft.DotNet.ILCompiler.LLVM.AspNetCore (UseJSHostServer), and returns its responses, with the body
// streamed in the chunks the application flushes. "exports" are the JS exports of the assembly of the package, which
// "serverAssembly" names (getAssemblyExports, or the result of startDotnetOnWorkers), after Main has started the host.
//
// A Fetch API handler, for Cloudflare Workers (where the host must be started in a request, not in the global scope):
//   import { createFetchHandler, serverAssembly } from "./dotnet.aspnetcore.js";
//   let handle;
//   export default {
//       fetch: (request, env, ctx) => runWithRuntimeJobs(ctx, async keepUntil => {
//           handle ??= createFetchHandler(await startDotnetOnWorkers({ ..., exportsAssemblyName: serverAssembly }));
//           return handle(request, keepUntil);
//       })
//   };
// A listener of the "http" module of Node.js:
//   http.createServer(createNodeRequestListener(await getAssemblyExports(serverAssembly))).listen(8080);

// The assembly with the server, whose exports the functions below take.
export const serverAssembly = "Microsoft.DotNet.ILCompiler.LLVM.AspNetCore.dll";

function serverOf(exports) {
    const server = exports?.DotNetJs?.AspNetCore?.JSHostServer;
    if (!server) {
        throw new Error(`These are not the exports of the ASP.NET Core server for JS hosts: reference the package Microsoft.DotNet.ILCompiler.LLVM.AspNetCore and pass the exports of ${serverAssembly}.`);
    }
    return server;
}

// Starts a request and waits for the start of its response: its status and headers (names and values in turn).
async function beginRequest(server, method, url, headers, body) {
    const id = await server.BeginRequestAsync(method, url, headers, body);
    const head = server.GetResponseHead(id);
    return { id, status: Number(head[0]), headers: head.slice(1) };
}

// The statuses whose responses have no body, which the Response constructor refuses a body for.
const nullBodyStatuses = [101, 103, 204, 205, 304];

// Returns a function that takes a Request and returns the Response of the application. The body streams after the
// function has returned: "keepUntil", when given, is called with a promise that settles once the body has been read
// (on Workers, the one that runWithRuntimeJobs passes to its work, which keeps the timers of the runtime working).
export function createFetchHandler(exports) {
    const server = serverOf(exports);
    return async function (request, keepUntil) {
        const body = request.body ? new Uint8Array(await request.arrayBuffer()) : null;
        const headers = [];
        for (const [name, value] of request.headers) headers.push(name, value);
        const response = await beginRequest(server, request.method, request.url, headers, body);
        const responseHeaders = new Headers();
        for (let i = 0; i < response.headers.length; i += 2) responseHeaders.append(response.headers[i], response.headers[i + 1]);

        if (request.method === "HEAD" || nullBodyStatuses.includes(response.status)) {
            server.EndRequest(response.id);
            return new Response(null, { status: response.status, headers: responseHeaders });
        }
        let finished;
        const done = new Promise(resolve => finished = resolve);
        const stream = new ReadableStream({
            async pull(controller) {
                try {
                    if (await server.ReadResponseAsync(response.id)) {
                        controller.enqueue(server.TakeResponseChunk(response.id));
                        return;
                    }
                    controller.close();
                } catch (err) {
                    controller.error(err);
                }
                server.EndRequest(response.id);
                finished();
            },
            cancel() {
                server.EndRequest(response.id);
                finished();
            },
        });
        if (keepUntil) keepUntil(done);
        return new Response(stream, { status: response.status, headers: responseHeaders });
    };
}

// Returns a listener for the "request" event of a server of the "http" (or "https") module of Node.js.
export function createNodeRequestListener(exports, { scheme = "http" } = {}) {
    const server = serverOf(exports);
    return async function (req, res) {
        let id;
        try {
            const chunks = [];
            for await (const chunk of req) chunks.push(chunk);
            const body = chunks.length > 0 ? new Uint8Array(Buffer.concat(chunks)) : null;
            const url = `${scheme}://${req.headers.host ?? "localhost"}${req.url}`;
            const response = await beginRequest(server, req.method, url, req.rawHeaders, body);
            id = response.id;
            // The client went away before the response ended.
            res.on("close", () => { if (!res.writableFinished) server.EndRequest(id); });
            res.writeHead(response.status, response.headers);
            while (await server.ReadResponseAsync(id)) {
                if (!res.write(server.TakeResponseChunk(id))) {
                    await new Promise(resolve => { res.once("drain", resolve); res.once("close", resolve); });
                }
            }
            res.end();
        } catch (err) {
            if (!res.headersSent) {
                res.statusCode = 500;
                res.end();
            } else {
                res.destroy(err);
            }
        } finally {
            if (id !== undefined) server.EndRequest(id);
        }
    };
}
