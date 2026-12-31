#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Check that loops test their addresses for null in front of the loop: a search when optimizing for size, a loop over the
elements of two spans, which LLVM then vectorizes, and an enumerator that goes through several arrays. Also compiles a loop
over a pointer for x86 and Arm64, whose null checks take the offset off a native integer address too."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
import tempfile


FIXTURE = """
using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

unsafe class NullCheck
{
    static int Main()
    {
        Scale(new Point[4], new Point[4]);
        Point* points = stackalloc Point[4];
        ScaleNext(points, 3);
        return Search(ref (new byte[64])[0], 64, 1) + (int)Sum(new Point[2][]) + Last(ref (new int[4])[0], 4, true);
    }

    struct Point { public float X, Y; }

    // Both fields use the address of the element. Only the start of each span can be null.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Scale(Span<Point> points, Span<Point> factors)
    {
        for (int i = 0; i < points.Length; i++)
        {
            points[i].X *= factors[i].X;
            points[i].Y *= factors[i].Y;
        }
    }

    // The address of the element is a pointer plus a constant offset.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ScaleNext(Point* points, int count)
    {
        for (int i = 0; i < count; i++, points++)
        {
            ref Point next = ref points[1];
            next.X *= 2;
            next.Y *= 3;
        }
    }

    // Without a loop, a check of "start" would only keep it alive next to "end".
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Last(ref int start, nint length, bool more)
    {
        ref int end = ref Unsafe.Add(ref start, length);
        int sum = Unsafe.Add(ref end, -1);
        if (more)
            sum += Unsafe.Add(ref end, -2);
        return sum;
    }

    ref struct Rows
    {
        readonly Point[][] _chunks;
        int _chunk, _row, _count;
        ref Point _current;

        public Rows(Point[][] chunks) => _chunks = chunks;
        public readonly Rows GetEnumerator() => this;
        public readonly ref Point Current => ref _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (++_row < _count)
            {
                _current = ref Unsafe.Add(ref _current, 1);
                return true;
            }
            if (_chunk >= _chunks.Length)
                return false;
            Span<Point> chunk = _chunks[_chunk++];
            _current = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(chunk);
            _row = 0;
            _count = chunk.Length;
            return true;
        }
    }

    // The next element follows from the current one. Only the first element of a chunk can be null.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static float Sum(Point[][] chunks)
    {
        float sum = 0;
        foreach (ref Point point in new Rows(chunks))
            sum += point.X * point.Y;
        return sum;
    }

    // The address of each vector follows from the first one, so only that one can be null.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Search(ref byte start, int length, byte value)
    {
        Vector128<byte> values = Vector128.Create(value);
        ref byte current = ref start;
        ref byte last = ref Unsafe.Add(ref start, length - 16);
        do
        {
            Vector128<byte> equals = Vector128.Equals(values, Vector128.LoadUnsafe(ref current));
            if (equals != Vector128<byte>.Zero)
                return (int)Unsafe.ByteOffset(ref start, ref current);
            current = ref Unsafe.Add(ref current, 16);
        }
        while (!Unsafe.IsAddressGreaterThan(ref current, ref last));
        return -1;
    }
}
"""


def body(ir, name):
    match = re.search(rf"^define [^\n]*NullCheck_NullCheck__{name}\b[^\n]*\{{\n(.*?)^\}}", ir, re.MULTILINE | re.DOTALL)
    if not match:
        raise RuntimeError(f"{name} is missing from the LLVM output")
    return match.group(1)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ilc", required=True, type=Path)
    parser.add_argument("--corelib", required=True, type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--clang", default="clang")
    parser.add_argument("--dump", type=Path, help="write the LLVM IR here")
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
        (directory / "NullCheck.cs").write_text(FIXTURE)
        subprocess.run([args.dotnet, str(csc), "/nologo", "/nostdlib", "/optimize", "/unsafe", f"/r:{corelib}",
                        "/out:NullCheck.exe", "NullCheck.cs"], cwd=temp, check=True)

        def compile(name, ilc_option, *clang_options):
            subprocess.run([*ilc, "NullCheck.exe", "-r", str(corelib), "--targetos:windows", "--targetarch:x64",
                            "--codegen:llvm", "--codegenopt:MaxLlvmModuleCount=1", ilc_option, "--reflectiondata:none",
                            "--instruction-set:x86-64-v3", "-o", f"{name}.o"], cwd=temp, check=True)
            ir = ""
            for module in sorted(directory.glob(f"{name}.*.bc")):
                subprocess.run([args.clang, "--target=x86_64-pc-windows-msvc", "-Wno-override-module", "-S",
                                "-emit-llvm", *clang_options, module.name, "-o", "output.ll"], cwd=temp, check=True)
                ir += (directory / "output.ll").read_text(encoding="utf-8")
            if args.dump:
                args.dump.with_suffix(f".{name}.ll").write_text(ir, encoding="utf-8")
            return ir

        search = body(compile("size", "--Os"), "Search")
        if "<16 x i8>" not in search or "ThrowNullReferenceException" not in search:
            raise RuntimeError("The search has no vectors or no null check:\n" + search)
        if re.search(r"= phi i1 .*\[ false,", search):
            raise RuntimeError("The loop tests in every iteration whether its first address was null:\n" + search)
        scale = body(compile("speed", "-O", "-O2"), "Scale")
        if not re.search(r"fmul <\d+ x float>", scale):
            raise RuntimeError("The loop over two spans is not vectorized:\n" + scale)
        rows = body(compile("rows", "-O"), "Sum")
        if not re.search(r"= phi i1 .*\bfalse, ", rows):
            raise RuntimeError("The enumerator tests the address of every element:\n" + rows)
        last = body(compile("last", "-O"), "Last")
        if re.search(r"icmp [^\n]*ptr %1\b", last):
            raise RuntimeError("The method checks the start of its array instead of the end that it uses:\n" + last)

        # The core library of each target is next to the one of x64.
        for architecture in "x86", "arm64":
            shutil.copyfile(args.corelib.with_name(f"{architecture}.dll"), corelib)
            subprocess.run([*ilc, "NullCheck.exe", "-r", str(corelib), "--targetos:windows", f"--targetarch:{architecture}",
                            "--codegen:llvm", "--codegenopt:MaxLlvmModuleCount=1", "-O", "--reflectiondata:none",
                            "-o", f"{architecture}.o"], cwd=temp, check=True)
    print("Verified that the null checks of the loops are in front of them")


if __name__ == "__main__":
    main()
