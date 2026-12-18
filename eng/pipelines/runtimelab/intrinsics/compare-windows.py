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

# 0x12 and 0x30 mix two inputs but keep each half in its original lane.
LOCAL_LOOPS = {"MixLocal": "vpaddd", "Lanes18": "vpsubq", "Lanes48": "vpsubq"}
STREAMS = {"ByteMax", "ByteSad", "FloatScale", "Saturate", "SseSum", "FmaDot", "RotateHash"}
LOOPS = {"Mix", "MixWide", "MixNegative", *LOCAL_LOOPS, *STREAMS}


def disassemble(name):
    # LINK /OPT:ICF can assign the same address to multiple overloads.
    link_map = (OUTPUT / f"{name}.map").read_text(encoding="utf-8", errors="replace")
    symbols = dict(re.findall(r" Fuzz_Fuzz__(Op\d+|Mix\w*|Lanes\d+) +([a-fA-F0-9]{16}) ", link_map))
    symbols.update(re.findall(r" Fuzz_SimdWorkloads__(\w+) +([a-fA-F0-9]{16}) ", link_map))
    if not LOOPS <= symbols.keys():
        raise RuntimeError(f"Missing loop symbols in {name}.map, rerun run-windows.ps1")
    listing = subprocess.check_output(
        ["llvm-objdump", "-d", "--no-show-raw-insn", OUTPUT / f"{name}.dll"], text=True)
    instructions = re.findall(r"^ *([0-9a-f]+):[ \t]+(\S+.*)", listing, re.MULTILINE)
    index = {int(address, 16): i for i, (address, _) in enumerate(instructions)}
    result = {}
    for symbol, address in symbols.items():
        start = index[int(address, 16)]
        block = []
        for i in range(start, len(instructions)):
            op = instructions[i][1].split()[0]
            block.append(op)
            if op in ("retq", "ret", "int3"):
                break
        result[symbol] = block
        if name == "llvm" and symbol in LOOPS:
            check_loop(symbol, link_map, [line for _, line in instructions[start:start + len(block)]])
    return result


def check_loop(symbol, link_map, lines):
    # Match the linked poll and trap flag by address. Other calls can be
    # present in cold blocks, including the null fault continuation.
    def references(target):
        address = re.search(rf" {target} +([a-fA-F0-9]{{16}}) ", link_map).group(1)
        return sum(hex(int(address, 16)) in line for line in lines)

    polls = references("RhpGcPoll")
    traps = references("RhpTrapThreads")
    if symbol == "Mix" and (any(line.startswith("vperm2") for line in lines)
                            or not any(line.startswith("vpaddd") and "%xmm" in line for line in lines)):
        raise RuntimeError("Cross-lane recurrence still permutes 256-bit values inside Mix")
    if symbol in LOCAL_LOOPS and not any(line.startswith(LOCAL_LOOPS[symbol]) and "%ymm" in line for line in lines):
        raise RuntimeError(f"Lane-local arithmetic should remain 256 bits wide in {symbol}")
    if symbol == "RotateHash" and not any(re.match(r"vpslld\s+\$(0xe|14),", line) for line in lines):
        raise RuntimeError("Expected the independent double rotation in RotateHash")
    if symbol == "MixNegative":
        if not any("$0x8000" in line or "$0x7fff" in line for line in lines):
            raise RuntimeError("Lost the null region check for a negative displacement")
    elif symbol == "MixWide":
        if polls != 1 or traps != 1:
            raise RuntimeError(f"Expected one back-edge poll in {symbol}, got {polls} calls and {traps} trap loads")
    elif polls or traps or not lines[0].startswith(("vmov", "movdqu")) or any("%rsp" in line or "%gs:" in line for line in lines):
        raise RuntimeError(f"Expected a frameless vector load and no polling in {symbol}")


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
