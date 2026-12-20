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
OPTIONAL = AES | {"X86Serialize", "Gfni"}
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
    "avx2,aes": (V3 | AES, {"X86Serialize", "Gfni"}),
    "x86-64-v4": (V3 | AVX512, OPTIONAL | EXTENSIONS | {"Avx10v1", "Avx10v2"}),
    "avx512,-optimistic": (V3 | AVX512, set()),
    "avx512v3": (V3 | AVX512 | EXTENSIONS, OPTIONAL | {"Avx10v1", "Avx10v2"}),
    "avx512,avx512bmm,-optimistic": (V3 | AVX512 | {"Avx512Bmm"}, set()),
    "avx10v2": (V3 | AVX512 | EXTENSIONS | {"Avx10v1", "Avx10v2"}, OPTIONAL),
}

ARM_OPTIONAL = {"Aes", "Crc32", "Dp", "Rdm", "Sha1", "Sha256"}
ARM_CASES = {
    "base": ({"AdvSimd"}, ARM_OPTIONAL),
    "-optimistic": ({"AdvSimd"}, set()),
    "armv8.2-a,aes,sha1,dotprod": ({"AdvSimd", "Aes", "Crc32", "Dp", "Rdm", "Sha1"}, {"Sha256"}),
    "sve2,sve_sha3,sve_sm4,sha3,sm4": ({"AdvSimd", "Sha3", "Sm4"}, ARM_OPTIONAL | {"Sve", "Sve2", "SveSha3", "SveSm4"}),
}


def fixture(families, arm):
    yield "#pragma warning disable SYSLIB5003"  # Experimental SVE APIs
    yield "using System; using System.Runtime.CompilerServices; using System.Runtime.Intrinsics." + ("Arm;" if arm else "X86;")
    if not arm:
        yield "using Vnni512 = System.Runtime.Intrinsics.X86.AvxVnni.V512;"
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
    parser.add_argument("--targetarch", choices=("arm64", "x64"), default="x64")
    args = parser.parse_args()
    arm = args.targetarch == "arm64"
    cases = ARM_CASES if arm else CASES
    triple = "aarch64-pc-windows-msvc" if arm else "x86_64-pc-windows-msvc"
    ilc = [str(args.ilc.resolve())]
    if args.ilc.suffix == ".dll":
        ilc.insert(0, args.dotnet)
    sdk = subprocess.check_output([args.dotnet, "--list-sdks"], text=True).splitlines()[-1]
    version, location = sdk.split(" [")
    csc = Path(location.rstrip("]")) / version / "Roslyn/bincore/csc.dll"
    families = sorted(set.union(*(required | optional for required, optional in cases.values())))
    if not arm:
        families.append("Vnni512")
    with tempfile.TemporaryDirectory() as temp:
        directory = Path(temp)
        corelib = directory / "System.Private.CoreLib.dll"
        shutil.copyfile(args.corelib, corelib)
        source = directory / "TrimCheck.cs"
        source.write_text("\n".join(fixture(families, arm)))
        subprocess.run([args.dotnet, str(csc), "/nologo", "/nostdlib", "/optimize", f"/r:{corelib}",
                        "/out:TrimCheck.exe", "TrimCheck.cs"], cwd=temp, check=True)
        for i, (flags, (required, optional)) in enumerate(cases.items()):
            expected = {"Yes" + name for name in required | optional} | {"No" + name for name in families if name not in required}
            subprocess.run([*ilc, "TrimCheck.exe", "-r", str(corelib), "--targetos:windows", "--targetarch:" + args.targetarch,
                            "--codegen:llvm", "--codegenopt:MaxLlvmModuleCount=1", "-O", "--reflectiondata:none", "--instruction-set:" + flags,
                            "--scandgmllog", "scan.dgml", "-o", f"output{i}.o"], cwd=temp, check=True)
            # Like NativeAOT, the scanner retains both paths for the explicitly
            # annotated V512 getter. Code generation resolves the AVX512v3 check.
            scan_expected = expected if arm else expected | {"YesVnni512"}
            check((directory / "scan.dgml").read_text(encoding="utf-8-sig"), scan_expected, flags + " scanner")
            if flags in ("x86-64-v4", "avx512v3", "avx10v2"):
                expected.add("YesVnni512")
                if flags != "x86-64-v4":
                    expected.remove("NoVnni512")
            modules = sorted(directory.glob(f"output{i}.*.bc"))
            if not modules:
                raise RuntimeError("ILC emitted no LLVM bitcode")
            symbols = ""
            for module in modules:
                subprocess.run([args.clang, "--target=" + triple, "-Wno-override-module", "-S", "-emit-llvm",
                                module.name, "-o", "output.ll"], cwd=temp, check=True)
                with (directory / "output.ll").open(encoding="utf-8") as ir:
                    symbols += "".join(line for line in ir if line.startswith("define "))
            check(symbols, expected, flags + " LLVM")
    print(f"Verified {len(families) * len(cases)} support decisions in both the scanner and LLVM")


if __name__ == "__main__":
    main()
