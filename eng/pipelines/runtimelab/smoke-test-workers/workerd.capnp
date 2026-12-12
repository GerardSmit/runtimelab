# The configuration of workerd, the runtime of Cloudflare Workers, for the published application: the modules of the
# Worker, and the internet as its outbound network. "run-in-workerd.mjs" serves it on 127.0.0.1:8787.
using Workerd = import "/workerd/workerd.capnp";

const config :Workerd.Config = (
  services = [
    (name = "main", worker = .worker),
    (name = "internet", network = (allow = ["public", "private", "local"])),
  ],
  sockets = [ (name = "http", address = "127.0.0.1:8787", http = (), service = "main") ],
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
  globalOutbound = "internet",
);
