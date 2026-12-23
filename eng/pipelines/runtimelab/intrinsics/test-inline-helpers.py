#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Check that the fast paths of the runtime helpers are inlined into their callers, except in code optimized for size."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
import tempfile


FIXTURE = """
using System;
using System.Runtime.CompilerServices;

class InlineCheck
{
    static int Main()
    {
        var a = new object[4];
        SetField(new Node(), a);
        SetRef(ref a[1], a);
        return Store(a, Environment.TickCount & 3, "x") + (a[0] == null ? 0 : 1);
    }

    // The array is not known to be exactly object[] and "o" is not known to be null, so the store calls
    // the helper that checks the element type.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Store(object[] a, int i, object o)
    {
        a[i] = o;
        return i;
    }

    // A store into the heap, which needs a write barrier.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void SetField(Node n, object o) => n.Value = o;

    // The reference can point outside of the heap, so the write barrier has to check that.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void SetRef(ref object r, object o) => r = o;
}

class Node
{
    public object Value;
}
"""


def compile_fixture(ilc, clang, corelib, directory, optimization):
    for module in directory.glob("output.*"):
        module.unlink()
    subprocess.run([*ilc, "InlineCheck.exe", "-r", str(corelib), "--targetos:windows", "--targetarch:x64",
                    "--codegen:llvm", "--codegenopt:MaxLlvmModuleCount=1", optimization, "--reflectiondata:none",
                    "-o", "output.o"], cwd=directory, check=True)
    ir = ""
    for module in sorted(directory.glob("output.*.bc")):
        # Optimize, so that the inlined fast paths show up in the caller.
        subprocess.run([clang, "--target=x86_64-pc-windows-msvc", "-Wno-override-module", "-O2", "-S",
                        "-emit-llvm", module.name, "-o", "output.ll"], cwd=directory, check=True)
        ir += (directory / "output.ll").read_text(encoding="utf-8")
    return ir


def body(ir, name):
    match = re.search(rf"^define [^\n]*InlineCheck_InlineCheck__{name}\b[^\n]*\{{\n(.*?)^\}}", ir, re.MULTILINE | re.DOTALL)
    if not match:
        raise RuntimeError(f"{name} is missing from the LLVM output")
    return match.group(1)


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
        (directory / "InlineCheck.cs").write_text(FIXTURE)
        subprocess.run([args.dotnet, str(csc), "/nologo", "/nostdlib", "/optimize", f"/r:{corelib}",
                        "/out:InlineCheck.exe", "InlineCheck.cs"], cwd=temp, check=True)
        for optimization, inlined in ("-O", True), ("--Os", False):
            ir = compile_fixture(ilc, args.clang, corelib, directory, optimization)
            for name, helper, fast_path in (("Store", "TypeCast__StelemRef", "TypeCast__StelemRef.inline.exit"),
                                            ("SetField", "RhpAssignRef", "@g_ephemeral_low"),
                                            ("SetRef", "RhpCheckedAssignRef", "@g_lowest_address")):
                text = body(ir, name)
                if (fast_path in text) != inlined:
                    problem = "does not inline" if inlined else "inlines"
                    raise RuntimeError(f"With {optimization}, {name} {problem} the fast path of {helper}:\n{text}")
                if not inlined and not re.search(rf"\bcall [^\n]*{helper}\(", text):
                    raise RuntimeError(f"With {optimization}, {name} does not call {helper}:\n{text}")
    print("Verified the array element store and the write barriers")


if __name__ == "__main__":
    main()
