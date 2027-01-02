// Runs the application in wasmtime (WASMTIME_P3, or the one on the path) against an HTTP server, and TCP and UDP servers.
// Usage: node run.mjs <component.wasm>
// WASMTIME_THREADS=1 turns on the cooperative threads of the component model, for an application with WasmEnableThreads.
import { spawn } from "node:child_process";
import { createSocket } from "node:dgram";
import { createServer } from "node:http";
import { createServer as createTcpServer } from "node:net";
import { argv, env, exit } from "node:process";

const server = createServer(async (request, response) => {
    switch (new URL(request.url, "http://localhost").pathname) {
        case "/get":
            response.setHeader("X-Test", ["a", "b"]);
            response.setHeader("Content-Type", "text/plain; charset=utf-8");
            response.end(`Hello ${request.headers["x-name"]} from ${request.method}`);
            break;
        case "/echo": {
            // The chunks as they arrive, to show that the body is a stream.
            response.setHeader("X-Length", request.headers["content-length"] ?? "none");
            response.setHeader("Trailer", "X-Chunks");
            let chunks = 0;
            try {
                for await (const chunk of request) {
                    chunks++;
                    response.write(chunk);
                }
            } catch {
                // The client gave up on the request.
                response.destroy();
                break;
            }
            response.addTrailers({ "X-Chunks": `${chunks}` });
            response.end();
            break;
        }
        case "/length":
            // Only answers once it has the whole body.
            request.on("error", () => { });
            request.resume();
            request.on("end", () => response.end("complete"));
            break;
        case "/large":
            response.end(Buffer.alloc(1_000_000, "x"));
            break;
        case "/slow":
            response.write("first");
            setTimeout(() => response.end("second"), 200);
            break;
        case "/never":
            break;
        case "/truncated":
            response.setHeader("Content-Length", "100");
            response.write("not all of it");
            setTimeout(() => response.destroy(), 50);
            break;
        default:
            response.statusCode = 404;
            response.end();
            break;
    }
});

const echo = createTcpServer(socket => {
    socket.setNoDelay(true);
    socket.on("error", () => { });
    socket.pipe(socket);
});

const udpEcho = createSocket("udp4");
udpEcho.on("message", (message, sender) => udpEcho.send(message, sender.port, sender.address));

// Counts what the application sends before it ends.
let sinkLength = 0;
let sinkEnded;
const sinkEnd = new Promise(resolve => sinkEnded = resolve);
const sink = createTcpServer(socket => {
    socket.on("data", data => sinkLength += data.length);
    socket.on("error", () => { });
    socket.on("close", sinkEnded);
});

server.listen(0, "127.0.0.1", () => echo.listen(0, "127.0.0.1", () => sink.listen(0, "127.0.0.1", () => udpEcho.bind(0, "127.0.0.1", () => {
    const wasmtime = spawn(env.WASMTIME_P3 || "wasmtime", ["run", ...(env.WASMTIME_THREADS === "1" ? ["-W", "component-model-threading=y"] : []), "-W", "timeout=60s", "-S", "http", "-S", "inherit-network", "-S", "allow-ip-name-lookup", "-S", "tcp", "-S", "udp", argv[2], `http://127.0.0.1:${server.address().port}`, `${echo.address().port}`, `${sink.address().port}`, `${udpEcho.address().port}`], { stdio: "inherit" });
    wasmtime.on("error", error => { console.error(error); exit(1); });
    wasmtime.on("exit", async code => {
        if (code === 100) {
            await sinkEnd;
            if (sinkLength !== 4_000_000) {
                console.error(`The server received ${sinkLength} of 4000000 bytes.`);
                exit(1);
            }
        }
        exit(code ?? 1);
    });
}))));
