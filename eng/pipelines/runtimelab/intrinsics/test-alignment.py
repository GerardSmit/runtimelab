#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Check the alignment of memory accesses: known where the type or the address proves it, one byte elsewhere."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
import tempfile


FIXTURE = """
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

struct Managed
{
    public object Reference;
    public long Number;
    public object Other;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public long InstanceMethod() => Number;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
struct Packed
{
    public byte Tag;
    public long First;
    public long Second;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public long InstanceMethod() => First;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
ref struct PackedByref
{
    public byte Tag;
    public ref long First;
    public ref long Second;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
struct PackedNumber
{
    public long Number;
    public byte Tag;
}

struct Pair
{
    public long First;
    public long Second;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
struct PackedPair
{
    public Pair Pair;
    public byte Tag;
}

unsafe class AlignmentCheck
{
    static int Main()
    {
        Managed managed = default;
        Packed packed = default;
        byte* bytes = stackalloc byte[32];
        CopyManaged(&managed, &managed);
        CopyManagedUnaligned(ref bytes[1], ref bytes[1]);
        CopyPacked(ref packed, ref packed);
        CopyPackedByref((PackedByref*)bytes, (PackedByref*)bytes);
        return (int)(managed.InstanceMethod() + packed.InstanceMethod() + ReadUnaligned(ref bytes[1])) +
               (CompareString(Environment.NewLine) ? 1 : 0) + (LoadReference(&managed) == null ? 1 : 0) +
               (int)Fields((PackedNumber*)bytes, new PackedNumber[2], (PackedPair*)bytes, (Pair*)bytes);
    }

    static long Fields(PackedNumber* numbers, PackedNumber[] array, PackedPair* pairs, Pair* pair)
    {
        WritePacked(ref *numbers, 1);
        AddPacked(ref *numbers);
        AddElement(array, 1);
        AddIndexed(numbers, 1);
        return ReadPacked(ref *numbers) + ReadElement(array, 1) + ReadNested(ref *pairs) + ReadPair(ref *pair) +
               ReadByref(ref pair->First);
    }

    // A field of a "Pack=1" struct reached through a byref or a variable index can be at any address.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ReadPacked(ref PackedNumber s) => s.Number;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WritePacked(ref PackedNumber s, long value) => s.Number = value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AddPacked(ref PackedNumber s) => s.Number += 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ReadElement(PackedNumber[] array, int i) => array[i].Number;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AddElement(PackedNumber[] array, int i) => array[i].Number += 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AddIndexed(PackedNumber* numbers, int i) => numbers[i].Number += 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ReadNested(ref PackedPair s) => s.Pair.First;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ReadPair(ref Pair s) => s.First;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ReadByref(ref long value) => value;

    // The characters start at a multiple of four bytes from the object, which is aligned.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool CompareString(string s) => s == "unrolled";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object LoadReference(Managed* from) => from->Reference;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CopyManaged(Managed* to, Managed* from) => *to = *from;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CopyManagedUnaligned(ref byte to, ref byte from) =>
        Unsafe.WriteUnaligned(ref to, Unsafe.ReadUnaligned<Managed>(ref from));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CopyPacked(ref Packed to, ref Packed from) => to = from;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CopyPackedByref(PackedByref* to, PackedByref* from) => *to = *from;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ReadUnaligned(ref byte address) => Unsafe.ReadUnaligned<long>(ref address);
}
"""


def check(ir, name, pattern, expected):
    """Compare the alignments that "pattern" captures in a method. An access without one captures an empty string."""
    match = re.search(rf"^define [^\n]*_{name}\b[^\n]*\{{\n.*?^\}}", ir, re.MULTILINE | re.DOTALL)
    if not match:
        raise RuntimeError(f"{name} is missing from the LLVM output")
    found = set(re.findall(pattern, match.group(0), re.MULTILINE))
    if found != {expected}:
        raise RuntimeError(f"{name}: expected alignment {expected or 'none'}, found {sorted(found)}:\n{match.group(0)}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ilc", required=True, type=Path)
    parser.add_argument("--corelib", required=True, type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--clang", default="clang")
    args = parser.parse_args()
    ilc = [str(args.ilc.resolve())]
    if args.ilc.suffix == ".dll":
        ilc.insert(0, args.dotnet)
    sdk = subprocess.check_output([args.dotnet, "--list-sdks"], text=True).splitlines()[-1]
    version, location = sdk.split(" [")
    csc = Path(location.rstrip("]")) / version / "Roslyn/bincore/csc.dll"
    with tempfile.TemporaryDirectory() as temp:
        directory = Path(temp)
        corelib = directory / "System.Private.CoreLib.dll"
        shutil.copyfile(args.corelib, corelib)
        (directory / "AlignmentCheck.cs").write_text(FIXTURE)
        subprocess.run([args.dotnet, str(csc), "/nologo", "/nostdlib", "/optimize", "/unsafe", "/nowarn:8500",
                        f"/r:{corelib}", "/out:AlignmentCheck.exe", "AlignmentCheck.cs"], cwd=temp, check=True)
        subprocess.run([*ilc, "AlignmentCheck.exe", "-r", str(corelib), "--targetos:windows", "--targetarch:x64",
                        "--codegen:llvm", "--codegenopt:MaxLlvmModuleCount=1", "-O", "--reflectiondata:none",
                        "-o", "output.o"], cwd=temp, check=True)
        ir = ""
        for module in sorted(directory.glob("output.*.bc")):
            # Print the output of the JIT as it is, before LLVM derives alignments of its own.
            subprocess.run([args.clang, "--target=x86_64-pc-windows-msvc", "-Wno-override-module", "-O2", "-Xclang",
                            "-disable-llvm-passes", "-S", "-emit-llvm", module.name, "-o", "output.ll"],
                           cwd=temp, check=True)
            text = (directory / "output.ll").read_text(encoding="utf-8")
            # Replace the references to the "!align" metadata by its value.
            metadata = dict(re.findall(r"^!(\d+) = !\{i64 (\d+)\}$", text, re.MULTILINE))
            ir += re.sub(r"!align !(\d+)", lambda reference: f"!align {metadata[reference.group(1)]}", text)
        check(ir, "CompareString", r"= load <16 x i8>, .*, align (\d+)", "4")
        check(ir, "LoadReference", r"= load ptr, ptr %1, align 8(?:.*!align (\d+))?", "8")
        check(ir, "CopyManaged", r"= load <\{.*, align (\d+)", "8")
        check(ir, "CopyManagedUnaligned", r"= load <\{.*, align (\d+)", "1")
        check(ir, "CopyPacked", r"(?:load|store) <\{.*, align (\d+)", "1")
        check(ir, "CopyPackedByref", r"(?:load|store) <\{.*, align (\d+)", "1")
        access = r"(?:= load i64, ptr [^,]+|store i64 %[^,]+, ptr [^,]+), align (\d+)"
        for name in ["ReadPacked", "WritePacked", "AddPacked", "ReadElement", "AddElement", "AddIndexed", "ReadNested"]:
            check(ir, name, access, "1")
        check(ir, "ReadPair", access, "8")
        check(ir, "ReadByref", access, "8")
        check(ir, "ReadUnaligned", r"= load i64, ptr %1, align (\d+)", "1")
        check(ir, "Managed__InstanceMethod", r"^define .*, ptr(?: align (\d+))? %1\)", "8")
        check(ir, "Packed__InstanceMethod", r"^define .*, ptr(?: align (\d+))? %1\)", "")
    print("Verified the alignment of memory accesses")


if __name__ == "__main__":
    main()
