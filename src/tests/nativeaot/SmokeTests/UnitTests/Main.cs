// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;

bool success = true;

// NAOT-LLVM: BasicThreading runs without threads too, it only starts them where Thread.Start works.
success &= RunTest(BasicThreading.Run);
success &= RunTest(Delegates.Run);
success &= RunTest(Generics.Run);
success &= RunTest(Interfaces.Run);
#if !CODEGEN_WASM || WASM_THREADS
success &= RunTest(Threading.Run);
#else
success &= RunTest(Threading.RunWithoutThreads);
#endif
success &= RunTest(Devirtualization.Run);
success &= RunTest(StackTraces.Run);
success &= RunTest(Ordering.Run);
success &= RunTest(MiscTests.Run);
// NAOT-LLVM: Signatures over the 1000 parameters a WebAssembly function type can have.
success &= RunTest(ManyParameters.Run);
// NAOT-LLVM: Exercise lowering of scalar intrinsics and memory accesses in the native smoke suite.
success &= RunTest(LlvmCodegenTests.Run);

return success ? 100 : 1;

static bool RunTest(Func<int> t, [CallerArgumentExpression(nameof(t))] string name = null)
{
    Console.WriteLine($"===== Running test {name} =====");
    bool success = true;
    try
    {
        success = t() == 100;
    }
    catch (Exception ex)
    {
        Console.WriteLine(ex.ToString());
        success = false;
    }
    Console.WriteLine($"===== Test {name} {(success ? "succeeded" : "failed")} =====");
    return success;
}
