#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Check that a loop whose first address can be null tests it once, in front of the loop, when optimizing for size."""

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

class NullCheck
{
    static int Main() => Search(ref (new byte[64])[0], 64, 1);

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
        subprocess.run([*ilc, "NullCheck.exe", "-r", str(corelib), "--targetos:windows", "--targetarch:x64",
                        "--codegen:llvm", "--codegenopt:MaxLlvmModuleCount=1", "--Os", "--reflectiondata:none",
                        "--instruction-set:x86-64-v3", "-o", "output.o"], cwd=temp, check=True)
        ir = ""
        for module in sorted(directory.glob("output.*.bc")):
            subprocess.run([args.clang, "--target=x86_64-pc-windows-msvc", "-Wno-override-module", "-S", "-emit-llvm",
                            module.name, "-o", "output.ll"], cwd=temp, check=True)
            ir += (directory / "output.ll").read_text(encoding="utf-8")
        if args.dump:
            args.dump.write_text(ir, encoding="utf-8")
        search = body(ir, "Search")
        if "<16 x i8>" not in search or "ThrowNullReferenceException" not in search:
            raise RuntimeError("The search has no vectors or no null check:\n" + search)
        if re.search(r"= phi i1 .*\[ false,", search):
            raise RuntimeError("The loop tests in every iteration whether its first address was null:\n" + search)
    print("Verified that the null check of the loop is in front of it")


if __name__ == "__main__":
    main()
