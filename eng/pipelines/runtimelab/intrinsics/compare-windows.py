#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Compare linked win-x64 fuzz wrappers after run-windows.ps1.

Count instructions in layout order through the first return. This describes
the compiler output, not executed instruction counts. Branches, out-of-line
helpers and GC polls can differ. The TSV identifies wrappers to inspect.
"""

import re
import statistics
import subprocess
from pathlib import Path


OUTPUT = Path(__file__).resolve().parents[4] / "artifacts/tests/llvm-intrinsics/win-x64"


def disassemble(name):
    # LINK /OPT:ICF can assign the same address to multiple overloads.
    symbols = dict(re.findall(
        r" Fuzz_Fuzz__(Op\d+|Mix) +([a-fA-F0-9]{16}) ",
        (OUTPUT / f"{name}.map").read_text(encoding="utf-8", errors="replace")))
    listing = subprocess.check_output(
        ["llvm-objdump", "-d", "--no-show-raw-insn", OUTPUT / f"{name}.dll"], text=True)
    instructions = re.findall(r"^ *([0-9a-f]+):[ \t]+(\S+)", listing, re.MULTILINE)
    index = {int(address, 16): i for i, (address, _) in enumerate(instructions)}
    result = {}
    for symbol, address in symbols.items():
        start = index[int(address, 16)]
        block = []
        for i in range(start, len(instructions)):
            op = instructions[i][1]
            block.append(op)
            if op in ("retq", "ret", "int3"):
                break
        result[symbol] = block
    return result


def main():
    names = (OUTPUT / "methods.txt").read_text().splitlines()
    stock = disassemble("stock")
    llvm = disassemble("llvm")
    wrappers = [f"Op{i}" for i in range(len(names))]
    rows = [(name, len(stock[key]), len(llvm[key])) for key, name in zip(wrappers, names)]
    with (OUTPUT / "instructions.tsv").open("w", encoding="utf-8") as file:
        print("Method\tNativeAOT\tNativeAOT-LLVM", file=file)
        for row in rows:
            print(*row, sep="\t", file=file)
    for label, blocks in (("NativeAOT", stock), ("NativeAOT-LLVM", llvm)):
        counts = [len(blocks[key]) for key in wrappers]
        print(f"{label} through first return: {len(counts)} wrappers, median {statistics.median(counts):g}")
        print(f"  Mix: {' '.join(blocks['Mix'])}")
    shorter = sum(b < a for _, a, b in rows)
    equal = sum(b == a for _, a, b in rows)
    print(f"LLVM: {shorter} shorter, {equal} equal, {len(rows) - shorter - equal} longer")


if __name__ == "__main__":
    main()
