// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The timers of the browser runtime (TimerQueue.Browser.cs).
addToLibrary({
    // Cancels a timeout of "emscripten_set_timeout". That one holds the runtime alive until its callback runs, when the
    // build counts that ("EXIT_RUNTIME" or threads); "clearTimeout" alone would leave the runtime held forever. The macro
    // releases it only in the builds where "emscripten_set_timeout" took it.
    NaotTimers_ClearTimeout__deps: ['$runtimeKeepalivePop'],
    NaotTimers_ClearTimeout: (id) => {
        clearTimeout(id);
        {{{ runtimeKeepalivePop() }}}
    },
});
