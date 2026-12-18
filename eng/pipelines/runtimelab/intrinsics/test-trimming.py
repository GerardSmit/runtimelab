#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Check both sides of IsSupported branches in the ILC scanner graph and LLVM output."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
import tempfile


# Each entry lists the required and runtime-checked families. All others must be trimmed.
BASE = {"Sse2"}
AVX2_GROUP = {"Bmi1", "Bmi2", "Lzcnt", "Fma", "Avx2"}
AES = {"Aes", "Pclmulqdq"}
OPTIONAL = AES | {"X86Serialize"}
V3 = BASE | AVX2_GROUP | {"Avx"}
AVX512 = {"Avx512F", "Avx512BW", "Avx512CD", "Avx512DQ"}
EXTENSIONS = {"Avx512Vbmi", "Avx512Vbmi2"}
CASES = {
    "base": (BASE, OPTIONAL),
    "-optimistic": (BASE, set()),
    "avx,+optimistic": (BASE | {"Avx"}, OPTIONAL | AVX2_GROUP),
    "avx,-optimistic": (BASE | {"Avx"}, set()),
    "-avx2": (BASE, OPTIONAL),
    "x86-64-v3": (V3, OPTIONAL),
    "avx2,aes": (V3 | AES, {"X86Serialize"}),
    "x86-64-v4": (V3 | AVX512, OPTIONAL | EXTENSIONS),
    "avx512,-optimistic": (V3 | AVX512, set()),
    "avx512v3": (V3 | AVX512 | EXTENSIONS, OPTIONAL),
    "avx512,avx512bmm,-optimistic": (V3 | AVX512 | {"Avx512Bmm"}, set()),
}


def fixture(families):
    yield "using System; using System.Runtime.CompilerServices; using System.Runtime.Intrinsics.X86;"
    yield "class TrimCheck { static int Main() { int x = Environment.TickCount;"
    for name in families:
        yield f"x = {name}.IsSupported ? Yes{name}(x) : No{name}(x);"
    yield "return x; }"
    for index, name in enumerate(families):
        for bit, prefix in enumerate(("Yes", "No")):
            # Distinct bodies avoid identical method folding.
            yield "[MethodImpl(MethodImplOptions.NoInlining)]"
            yield f"static int {prefix}{name}(int x) => x * {index * 2 + bit + 2} + {index};"
    yield "}"


def check(text, expected, description):
    actual = set(re.findall(r"TrimCheck_TrimCheck__((?:Yes|No)\w+)", text))
    if actual != expected:
        raise RuntimeError(f"{description}: missing {expected - actual}, unexpected {actual - expected}")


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
    families = sorted(set.union(*(required | optional for required, optional in CASES.values())))
    with tempfile.TemporaryDirectory() as temp:
        directory = Path(temp)
        corelib = directory / "System.Private.CoreLib.dll"
        shutil.copyfile(args.corelib, corelib)
        source = directory / "TrimCheck.cs"
        source.write_text("\n".join(fixture(families)))
        subprocess.run([args.dotnet, str(csc), "/nologo", "/nostdlib", "/optimize", f"/r:{corelib}",
                        "/out:TrimCheck.exe", "TrimCheck.cs"], cwd=temp, check=True)
        for i, (flags, (required, optional)) in enumerate(CASES.items()):
            expected = {"Yes" + name for name in required | optional} | {"No" + name for name in families if name not in required}
            subprocess.run([*ilc, "TrimCheck.exe", "-r", str(corelib), "--targetos:windows", "--targetarch:x64",
                            "--codegen:llvm", "--codegenopt:MaxLlvmModuleCount=1", "-O", "--reflectiondata:none", "--instruction-set:" + flags,
                            "--scandgmllog", "scan.dgml", "-o", f"output{i}.o"], cwd=temp, check=True)
            check((directory / "scan.dgml").read_text(encoding="utf-8-sig"), expected, flags + " scanner")
            modules = sorted(directory.glob(f"output{i}.*.bc"))
            if not modules:
                raise RuntimeError("ILC emitted no LLVM bitcode")
            symbols = ""
            for module in modules:
                subprocess.run([args.clang, "--target=x86_64-pc-windows-msvc", "-Wno-override-module", "-S", "-emit-llvm",
                                module.name, "-o", "output.ll"], cwd=temp, check=True)
                with (directory / "output.ll").open(encoding="utf-8") as ir:
                    symbols += "".join(line for line in ir if line.startswith("define "))
            check(symbols, expected, flags + " LLVM")
    print(f"Verified {len(families) * len(CASES)} support decisions in both the scanner and LLVM")


if __name__ == "__main__":
    main()
