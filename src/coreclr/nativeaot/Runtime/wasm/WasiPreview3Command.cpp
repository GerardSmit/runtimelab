// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: the entry point of a WASI preview 3 application (WasiVersion=p3). The C library of the WASI SDK only has
// the "wasi:cli/run" export of preview 2, a synchronous function, which the component model does not allow to wait for
// waitables. The application is therefore linked without the start file of the C library ("crt1-command.o"), and this
// file takes its place with the async "run" function of preview 3. The function has the synchronous ABI: it may wait in
// place (waitable-set.wait), so Main runs on the stack of the export like on the other targets.

#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

// Weak: the C library of WASI SDK 33 has it, and the build links it in; the one of 35 does not.
extern "C" void __wasi_init_tp() __attribute__((weak));
extern "C" void __wasm_call_ctors();
extern "C" int __main_void();
extern "C" void __wasm_call_dtors();

__attribute__((import_module("wasi:cli/exit@0.3.0"), import_name("exit-with-code")))
extern "C" void WasiExitWithCode(int32_t code);

// Ends the process with a failure. The host only gets 8 bits, and a failure must not become 0.
static void ExitWithFailure(int exitCode)
{
    WasiExitWithCode((exitCode & 0xFF) != 0 ? (exitCode & 0xFF) : 1);
}

// "Environment.Exit" ends with "exit" of the C library, which tells the host no more than success or failure, as
// preview 2 does. The build wraps the function, so that a failure has the exit code that the return from Main has.
extern "C" __attribute__((noreturn)) void __real_SystemNative_Exit(int32_t exitCode);

extern "C" __attribute__((noreturn)) void __wrap_SystemNative_Exit(int32_t exitCode)
{
    if (exitCode != 0)
    {
        // As "SystemNative_Exit" and "main" do, for the test launchers.
        const char* printExitCode = getenv("DOTNET_WASI_PRINT_EXIT_CODE");
        if ((printExitCode != nullptr) && (strcmp(printExitCode, "1") == 0))
        {
            fprintf(stderr, "WASM EXIT %d\n", exitCode);
        }

        __wasm_call_dtors();
        ExitWithFailure(exitCode);
        __builtin_trap();
    }

    __real_SystemNative_Exit(exitCode);
}

// Returns the discriminant of a "result": 0 for ok, 1 for an error.
__attribute__((export_name("wasi:cli/run@0.3.0#run")))
extern "C" int32_t WasiPreview3Run()
{
    if (&__wasi_init_tp != nullptr)
    {
        __wasi_init_tp();
    }
    __wasm_call_ctors();

    int exitCode = __main_void();

    // Flush the streams of the C library and run its exit handlers.
    __wasm_call_dtors();

    if (exitCode != 0)
    {
        ExitWithFailure(exitCode);
    }

    return exitCode != 0;
}
