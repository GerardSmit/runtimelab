// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Prints the stack of an unhandled error on a web worker. The page only gets the message and the position where
// Emscripten threw the error again, not the error itself. Emscripten turns unhandled rejections into errors, and
// "err" sends the text to the "printErr" of the page.
if (ENVIRONMENT_IS_PTHREAD && !ENVIRONMENT_IS_NODE) {
    self.addEventListener('error', (e) => err('Unhandled error on a worker: ' + (e.error?.stack ?? e.message)));
}
