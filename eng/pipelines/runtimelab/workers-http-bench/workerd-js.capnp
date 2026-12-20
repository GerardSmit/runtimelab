# The configuration of workerd for the JS baseline Worker ("js-worker.mjs"). "run-bench.mjs" serves it on
# 127.0.0.1:8789.
using Workerd = import "/workerd/workerd.capnp";

const config :Workerd.Config = (
  services = [ (name = "main", worker = .worker) ],
  sockets = [ (name = "http", address = "127.0.0.1:8789", http = (), service = "main") ],
);

const worker :Workerd.Worker = (
  modules = [ (name = "js-worker.mjs", esModule = embed "js-worker.mjs") ],
  compatibilityDate = "2026-12-01",
);
