// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;

#if CODEGEN_WASM
// NAOT-LLVM: the compiler produces the data object and a number of LLVM bitcode modules.
string[] files = Directory.GetFiles("baseline");
if (files.Length < 2)
    throw new Exception("Expected an object file and at least one bitcode module");
if (Directory.GetFiles("compare").Length != files.Length)
    throw new Exception("Different number of files");

// Report all of the differences, not just the first one.
bool different = false;
foreach (string file in files)
{
    string name = Path.GetFileName(file);
    byte[] baseline = File.ReadAllBytes(file);
    byte[] compare = File.ReadAllBytes(Path.Combine("compare", name));

    Console.WriteLine($"{name}: baseline size {baseline.Length}, compare size {compare.Length}");

    if (!baseline.AsSpan().SequenceEqual(compare))
    {
        Console.WriteLine($"{name}: different at byte {baseline.AsSpan().CommonPrefixLength(compare)}");
        different = true;
    }
}

if (different)
    throw new Exception("Different output");
#else
using var baseline = File.OpenRead("baseline.object");
using var compare = File.OpenRead("compare.object");

Console.WriteLine($"Baseline size: {baseline.Length}");
Console.WriteLine($"Compare size: {compare.Length}");

if (baseline.Length != compare.Length)
    throw new Exception("Different sizes");

long length = baseline.Length;
for (int i = 0; i < length; i++)
{
    if (baseline.ReadByte() != compare.ReadByte())
        throw new Exception($"Different at byte {i}");
}
#endif

// We're not interested in running this, we just want some junk to compile
if (Environment.GetEnvironmentVariable("Never") == "Ever")
{
    Delegates.Run();
    Devirtualization.Run();
    Generics.Run();
    Interfaces.Run();
}

return 100;
