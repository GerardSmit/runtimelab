// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

if (args.Length != 0)
{
    return 1;
}

#if CONSOLE_NDS
Console.WriteLine("Hello from C# on the DS");
#else
Console.WriteLine("Hello from C#");
#endif
#if CONSOLE
Console.WriteLine(Marshal.PtrToStringUTF8(GetGreeting()));
#endif

int caught = 0;
try
{
    throw new InvalidOperationException();
}
catch (InvalidOperationException)
{
    caught++;
}

List<string> words = ["one", "two", "three"];
long product = words.Select(word => (long)word.Length * 1_000_000_007L).Aggregate(1L, (a, b) => unchecked(a * b));
GC.Collect();

// Reading any stream links the input of System.Console too.
using StreamReader reader = new(new MemoryStream("one\ntwo"u8.ToArray()));
bool read = reader.ReadLine() == "one" && reader.ReadToEnd() == "two";

double sevenths = words.Count / 7.0;
bool divided = Math.Round(sevenths * 1_000_000) == 428_571;

#if CONSOLE_WINCE
// A DLL of the device, whose functions some versions of Windows CE export by number only.
uint ticks = GetTickCountByName();
bool imported = GetTickCountByNumber() - ticks < 60_000;
#else
const bool imported = true;
#endif

bool passed = caught == 1 && read && divided && imported && product == unchecked(45L * 1_000_000_007L * 1_000_000_007L * 1_000_000_007L);
Console.WriteLine(passed ? "PASSED" : "FAILED");
// The line that eng/embedded/emulator/run.sh waits for.
Console.WriteLine($"PackageSmoke exit {(passed ? 100 : 1)}");
return passed ? 100 : 1;

#if CONSOLE
[DllImport("__Internal", EntryPoint = "get_greeting")]
static extern nint GetGreeting();
#endif
#if CONSOLE_WINCE
[DllImport("coredll.dll", EntryPoint = "GetTickCount")]
static extern uint GetTickCountByName();
[DllImport("coredll.dll", EntryPoint = "#535")]
static extern uint GetTickCountByNumber();
#endif
