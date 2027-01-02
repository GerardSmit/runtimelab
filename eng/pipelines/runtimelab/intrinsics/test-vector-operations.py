#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Check the machine code of vector operations that WebAssembly has no instruction for, on x64, x86 and ARM64."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
import tempfile


# The parameter and result types, the operation, and the expected instructions per target. The targets are ARM64, the default
# of x64 and x86, and both with AVX2. None is for an operation that the target has no vector instruction for.
OPERATIONS = {
    "LongToDouble": ("long", "double", "ConvertToDouble({0})", r"\bscvtf\s.*\.2d", r"\baddpd\b", r"\bvaddpd\b"),
    "ULongToDouble": ("ulong", "double", "ConvertToDouble({0})", r"\bucvtf\s.*\.2d", r"\baddpd\b", r"\bvaddpd\b"),
    "DoubleToLong": ("double", "long", "ConvertToInt64({0})", r"\bfcvtzs\s.*\.2d", None, None),
    "DoubleToULong": ("double", "ulong", "ConvertToUInt64({0})", r"\bfcvtzu\s.*\.2d", None, None),
    "DoubleToLongNative": ("double", "long", "ConvertToInt64Native({0})", r"\bfcvtzs\s.*\.2d", None, None),
    "DoubleToULongNative": ("double", "ulong", "ConvertToUInt64Native({0})", r"\bfcvtzu\s.*\.2d", None, None),
    "FloatToIntNative": ("float", "int", "ConvertToInt32Native({0})", r"\bfcvtzs\s.*\.4s", r"\bcvttps2dq\b", r"\bvcvttps2dq\b"),
    "Fma": ("float", "float", "FusedMultiplyAdd({0}, {1}, {2})", r"\bfmla\s.*\.4s", None, r"\bvfmadd\d+ps\b"),
    "FmaDouble": ("double", "double", "FusedMultiplyAdd({0}, {1}, {2})", r"\bfmla\s.*\.2d", None, r"\bvfmadd\d+pd\b"),
    "Estimate": ("float", "float", "MultiplyAddEstimate({0}, {1}, {2})", r"\bf(add|mla)\s.*\.4s", r"\baddps\b", r"\bvfmadd\d+ps\b"),
    "EstimateDouble": ("double", "double", "MultiplyAddEstimate({0}, {1}, {2})", r"\bf(add|mla)\s.*\.2d", r"\baddpd\b", r"\bvfmadd\d+pd\b"),
    "MinNative": ("float", "float", "MinNative({0}, {1})", r"\bfmin\s.*\.4s", r"\bminps\b", r"\bvminps\b"),
    "MaxNative": ("float", "float", "MaxNative({0}, {1})", r"\bfmax\s.*\.4s", r"\bmaxps\b", r"\bvmaxps\b"),
    "MinNativeDouble": ("double", "double", "MinNative({0}, {1})", r"\bfmin\s.*\.2d", r"\bminpd\b", r"\bvminpd\b"),
    "MaxNativeDouble": ("double", "double", "MaxNative({0}, {1})", r"\bfmax\s.*\.2d", r"\bmaxpd\b", r"\bvmaxpd\b"),
    # These shift each element by its own count. x86 only has an instruction for that with AVX2.
    "IsOdd": ("float", "float", "IsOddInteger({0})", r"\bushl\s.*\.4s", r"\bpslld\b", r"\bvpsllvd\b"),
    "IsOddDouble": ("double", "double", "IsOddInteger({0})", r"\bushl\s.*\.2d", r"\bpsllq\b", r"\bvpsllvq\b"),
}
# Instructions that show a longer sequence than needed: a check of the range, or an operation on one element.
UNEXPECTED = {
    "FloatToIntNative": r"\bv?cmp\w*ps\b",
    "Fma": r"\bfmadd\b|\bvfmadd\d+s[sd]\b",
    "FmaDouble": r"\bfmadd\b|\bvfmadd\d+s[sd]\b",
}
# The only calls that the code of an operation may have. "fma" is for x86 processors without an instruction for it.
ALLOWED_CALLS = r"ThrowNullReferenceException|RhpGcPoll|RhpFailFastForStackOverflow|\b_?fmaf?\b"
TARGETS = {
    "arm64": ("arm64", "aarch64-pc-windows-msvc", None, 3),
    "x64": ("x64", "x86_64-pc-windows-msvc", None, 4),
    "x86": ("x86", "i686-pc-windows-msvc", None, 4),
    "x64 with AVX2": ("x64", "x86_64-pc-windows-msvc", "avx2", 5),
    "x86 with AVX2": ("x86", "i686-pc-windows-msvc", "avx2", 5),
}


def fixture():
    methods = ""
    for name, (source, result, operation, *_) in OPERATIONS.items():
        operands = [f"Vector128.Load(({source}*)p + {index} * Vector128<{source}>.Count)" for index in range(3)]
        methods += f"""
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void {name}(byte* p) => Vector128.{operation.format(*operands)}.Store(({result}*)(p + 64));
"""
    calls = " ".join(f"{name}(p);" for name in OPERATIONS)
    return f"""
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

unsafe class Check
{{
    static int Main() {{ byte* p = stackalloc byte[128]; {calls} return p[64]; }}
{methods}}}
"""


def functions(assembly):
    """The instructions of each method of the fixture."""
    found, name = {}, None
    for line in assembly.splitlines():
        label = re.match(r'"?[\w$?@.]*Operations_Check__(\w+?)(?:@\d+)?"?:', line)
        if label:
            name = label.group(1)
            found[name] = []
        elif re.match(r"\s+\.(def|globl|section|text|seh_endproc|cfi_endproc)\b", line):
            name = None
        elif name and re.match(r"\s+[a-z]", line):
            found[name].append(line.strip())
    return found


def compile_fixture(args, directory, arch, triple, instruction_set):
    ilc = [str(args.ilc.resolve())]
    if args.ilc.suffix == ".dll":
        ilc.insert(0, args.dotnet)
    sdk = subprocess.check_output([args.dotnet, "--list-sdks"], text=True).splitlines()[-1]
    version, location = sdk.split(" [")
    csc = Path(location.rstrip("]")) / version / "Roslyn/bincore/csc.dll"
    shutil.copyfile(args.corelibs / f"{arch}.dll", directory / "System.Private.CoreLib.dll")
    (directory / "Operations.cs").write_text(fixture())
    subprocess.run([args.dotnet, str(csc), "/nologo", "/nostdlib", "/optimize", "/unsafe", "/r:System.Private.CoreLib.dll",
                    "/out:Operations.exe", "Operations.cs"], cwd=directory, check=True)
    options = [f"--instruction-set:{instruction_set}"] if instruction_set else []
    # Many modules, because only the ones with the fixture are compiled to machine code.
    subprocess.run([*ilc, "Operations.exe", "-r", "System.Private.CoreLib.dll", "--targetos:windows", f"--targetarch:{arch}",
                    "--codegen:llvm", "--codegenopt:MaxLlvmModuleCount=64", "-O", "--reflectiondata:none", *options,
                    "-o", "output.o"], cwd=directory, check=True)
    found = {}
    for module in directory.glob("output.*.bc"):
        if b"Operations_Check__" in module.read_bytes():
            subprocess.run([args.clang, f"--target={triple}", "-Wno-override-module", "-O2", "-S", module.name, "-o", "output.s"],
                           cwd=directory, check=True)
            found |= functions((directory / "output.s").read_text(encoding="utf-8"))
    return found


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ilc", required=True, type=Path)
    parser.add_argument("--corelibs", required=True, type=Path, help="the output directory of test-intrinsics.ps1")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--clang", default="clang")
    args = parser.parse_args()
    args.corelibs = args.corelibs.resolve()
    errors = []
    for target, (arch, triple, instruction_set, column) in TARGETS.items():
        with tempfile.TemporaryDirectory() as temp:
            found = compile_fixture(args, Path(temp), arch, triple, instruction_set)
        for name, operation in OPERATIONS.items():
            code = "\n".join(found.get(name, []))
            calls = [line for line in code.splitlines()
                     if re.match(r"(callq?|calll|blr?|jmpq?)\s+(?!\.?LBB)", line) and not re.search(ALLOWED_CALLS, line)]
            expected, unexpected = operation[column], UNEXPECTED.get(name)
            problem = ("no code" if not code else f"unexpected {calls[0]}" if calls else
                       f"no match for {expected}" if expected and not re.search(expected, code) else
                       f"a match for {unexpected}" if unexpected and re.search(unexpected, code) else None)
            if problem:
                errors.append(f"{name} on {target}: {problem}\n{code}")
    if errors:
        raise SystemExit("\n\n".join(errors))
    print(f"Verified {len(OPERATIONS)} vector operations on {len(TARGETS)} targets")


if __name__ == "__main__":
    main()
