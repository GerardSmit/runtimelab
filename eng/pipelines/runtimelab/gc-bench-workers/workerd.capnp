# The configuration of workerd, the runtime of Cloudflare Workers, for the published workload. "run-in-workerd.mjs"
# serves it on 127.0.0.1:8788.
using Workerd = import "/workerd/workerd.capnp";

const config :Workerd.Config = (
  services = [ (name = "main", worker = .worker) ],
  sockets = [ (name = "http", address = "127.0.0.1:8788", http = (), service = "main") ],
);

const worker :Workerd.Worker = (
  modules = [
    (name = "workers-entry.mjs", esModule = embed "workers-entry.mjs"),
    (name = "dotnet.workers.js", esModule = embed "dotnet.workers.js"),
    (name = "dotnet.js", esModule = embed "dotnet.js"),
    (name = "dotnet.native.js", esModule = embed "dotnet.native.js"),
    (name = "dotnet.runtime.js", esModule = embed "dotnet.runtime.js"),
    (name = "dotnet.native.wasm", wasm = embed "dotnet.native.wasm"),
  ],
  compatibilityDate = "2026-12-01",
);
