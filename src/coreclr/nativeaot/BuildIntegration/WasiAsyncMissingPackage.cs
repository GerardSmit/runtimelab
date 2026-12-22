// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: compiled into applications with WasiVersion=p3 that don't reference Microsoft.DotNet.ILCompiler.LLVM.Wasi, so
// that the use of its WasiAsync class is an error which names the package.
namespace System.Runtime.InteropServices.Wasi
{
    [Obsolete("WasiAsync needs the package Microsoft.DotNet.ILCompiler.LLVM.Wasi: add a PackageReference to it, with the version of the Microsoft.DotNet.ILCompiler.LLVM package.", error: true)]
    internal static class WasiAsync
    {
    }
}
