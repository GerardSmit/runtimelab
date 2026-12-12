// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: Preloaded into the one-shot Rollup build of DotNetJs.proj ("node --require").
//
// The TypeScript plugin compiles through a TypeScript watch program, also for a single build, and that program
// opens a file system watcher for every source file and a recursive one for "node_modules": about two thousand
// per run. On Windows, closing them sometimes left the Node process running after the bundles were written, and
// the build waited for it forever. Nothing is watched in a single build, so the watchers do nothing here.

"use strict";

const fs = require("fs");
const { EventEmitter } = require("events");

fs.watch = function () {
    const watcher = new EventEmitter();
    watcher.close = () => { };
    watcher.ref = () => watcher;
    watcher.unref = () => watcher;
    return watcher;
};
