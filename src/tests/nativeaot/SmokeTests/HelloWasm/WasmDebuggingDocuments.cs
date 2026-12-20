// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
// Part of the manual WASM debugging test (see "WasmDebugging.cs"): methods whose sequence points belong to more than one
// document, because of "#line" directives. The line numbers and file names here are asserted by "WasmDebugging.py".
//
using System.Diagnostics;
using System.Runtime.CompilerServices;

unsafe partial class Program
{
    private static void TestMultipleDocuments(int p1)
    {
        int result = DocumentsCallee(p1);
        Debugger.Break(); // "result" should be equal to "10"; the location should be in "WasmDebuggingDocuments.cs".
#line 3000 "WasmDebuggingRedirected.cs"
        result++;
        Debugger.Break(); // The location should be in "WasmDebuggingRedirected.cs", line 3001; "result" should be "11".
#line default
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DocumentsCallee(int value)
    {
#line 2000 "WasmDebuggingRedirected.cs"
        int tripled = value * 3;
        Debugger.Break(); // The location should be in "DocumentsCallee", "WasmDebuggingRedirected.cs", line 2001.
#line default
        return tripled + 1;
    }
}
