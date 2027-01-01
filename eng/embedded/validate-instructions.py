#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Check ILC objects and linked console and ARMv6 Linux ELFs with the GNU objdump of their SDK."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import collections
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

# ELF e_machine, tool, disassembler dialect. Espresso shares the Broadway
# instruction subset used by this port. GNU has no Espresso dialect.
ARM, MIPS, PPC = 40, 8, 20
PROFILES = {
    "nds-service": (ARM, "arm-none-eabi-objdump", "-m", "armv4t"),
    "nds": (ARM, "arm-none-eabi-objdump", "-m", "armv5te"),
    # ARMv4T, but the disassembler only names LDRD and STRD, the likely mistakes, when it knows ARMv5TE.
    "wince": (ARM, "arm-none-eabi-objdump", "-m", "armv5te"),
    "horizon": (ARM, "arm-none-eabi-objdump", "-m", "armv6k"),
    "vita": (ARM, "arm-vita-eabi-objdump", "-m", "armv7"),
    # Needs the mapping symbols: publish the app with StripSymbols=false.
    "linux-armv6": (ARM, "arm-linux-gnueabihf-objdump", "-m", "armv6k"),
    "psp": (MIPS, "psp-objdump", "-m", "mips:allegrex"),
    "gamecube": (PPC, "powerpc-eabi-objdump", "-M", "gekko"),
    "wii": (PPC, "powerpc-eabi-objdump", "-M", "broadway"),
    "wiiu": (PPC, "powerpc-eabi-objdump", "-M", "broadway"),
}
HIGH_VFP = re.compile(r"\b(?:d(?:1[6-9]|2\d|3[01])|q\d+)\b")
# GNU -m still recognizes optional ARM extensions, including NEON.
NEON = re.compile(r"v(?:ld[1-4]|st[1-4]|ext|tbl|tbx|zip|uzp|trn|dup|rev|and|orr|eor|bic|mvn|bsl|bit|bif|p(?:add|sub|max|min)|q|rsh|sh|ceq|cge|cgt|cle|clt|cnt|tst)|v\w+\.(?:i|p|s|u)\d+$")


def arm_issue(target, raw, op, args):
    # GNU can render a divide as <UNDEFINED> when forced to an older CPU.
    if op.startswith(("udiv", "sdiv")) or (len(raw) == 8 and raw[1:3] in ("71", "73")
                                           and raw[4] == "f" and raw[6] == "1"):
        return "integer divide"
    if raw.startswith(("fb9", "fbb")) and re.fullmatch(r"fb[9b]. f.f.", raw):
        return "Thumb integer divide"
    if target in ("nds-service", "wince") and op.startswith(("blx", "clz", "pld", "ldrd", "strd", "qadd", "qsub")):
        return "requires ARMv5 or later"
    if target.startswith(("nds", "wince")) and op.startswith(("ldrex", "strex", "movw", "movt", "dmb", "dsb", "isb",
                                                 "rev", "rbit", "ubfx", "sbfx", "bfi", "bfc", "cps", "it")):
        return "requires ARMv6 or later"
    if target != "vita" and op.endswith(".w"):
        return "Thumb-2"
    if target in ("horizon", "linux-armv6") and op.startswith(("movw", "movt", "rbit", "ubfx", "sbfx", "bfi", "bfc", "dmb", "dsb", "isb")):
        return "requires ARMv6T2 or later"
    if target != "vita" and op.startswith(("ldc", "stc")) and re.match(r"p?1,", args):
        return "unsupported coprocessor 1 (WMMX)"
    if op.startswith(("v", "fldm", "fstm")):
        if target.startswith(("nds", "wince")):
            return "VFP/NEON"
        if op.startswith(("vfma", "vfms", "vfnm", "vrint", "vmaxnm", "vminnm")):
            return "requires VFPv4 or later"
        if target in ("horizon", "linux-armv6"):
            if HIGH_VFP.search(args.partition("@")[0]) or NEON.match(op):
                return "NEON or high VFP register"
            if op.startswith("vmov") and "#" in args.partition("@")[0]:
                return "VFPv3 immediate"
    return None


def classify(target, raw, op, args, symbol, linked, cemu):
    """Return severity and reason. Keep unclassified data visible for review."""
    machine = PROFILES[target][0]
    if machine == ARM:
        if op in (".word", ".short", ".byte"):
            return "data", None  # ARM $d mapping symbols
        issue = arm_issue(target, raw, op, args)
        if issue:
            return "error", issue
    elif machine == PPC:
        if cemu and op == "crnand":
            return "error", "Cemu 2.6 lacks crnand"
    elif op in ("dadd", "daddiu", "daddu", "dsub", "dsubu", "ld", "sd", "lld", "scd", "ldl", "ldr", "sdl", "sdr"):
        return "error", "64-bit MIPS"
    if op.startswith(".") or op in ("@", "<unknown>", "(bad)", "unknown", "undefined") or "UNDEFINED" in args:
        return "warning", "unclassified encoding or padding"
    return "instruction", None


def check_powerpc_extensions(tool, findings, counts):
    # Gekko paired singles overlap the AltiVec opcode space. Only re-decode
    # words the console dialect rejected. Keep unknown data as warnings.
    words = {f["raw"] for f in findings.values() if f["instruction"].startswith(".long")}
    if not words:
        return
    ordered = sorted(words)
    with tempfile.TemporaryDirectory() as directory:
        binary = Path(directory) / "words.bin"
        binary.write_bytes(bytes.fromhex(" ".join(ordered)))
        output = subprocess.check_output(
            [tool, "-Dzw", "-b", "binary", "-m", "powerpc:common", "-EB", "-M", "any", str(binary)],
            text=True, env=dict(os.environ, LC_ALL="C"))
    decoded = {}
    for line in output.splitlines():
        if ":\t" in line:
            address, _, body = line.partition(":\t")
            decoded[ordered[int(address, 16) // 4]] = body.partition("\t")[2].strip()
    for finding in findings.values():
        extension = decoded.get(finding["raw"], "")
        if extension and not extension.startswith("."):
            finding.update(level="error", reason="outside console PowerPC dialect", instruction=extension)
            counts["warning"] -= finding["count"]
            counts["error"] += finding["count"]


def linker_data(path, target):
    """Match only complete words with a known value at a GNU ld map address."""
    words = {}
    if target not in ("nds", "nds-service", "gamecube", "wii") or not path.is_file():
        return words
    text = path.read_text(errors="replace")
    # ld can insert a 6-byte fill between Thumb functions. GNU objdump
    # prints the first four bytes as one invalid Thumb-2 instruction.
    fill = "ff" if target.startswith("nds") else "00000000"
    pattern = rf"^ \*fill\*\s+(0x[0-9a-f]+)\s+(0x[0-9a-f]+) {fill}$"
    for address, size in re.findall(pattern, text, re.MULTILINE):
        start = int(address, 16)
        # Only instruction alignment gaps, never large reserved areas.
        for offset in range(0, min(int(size, 16), 32) - 3, 4):
            words[start + offset] = fill.ljust(8, fill[0])
    if target in ("gamecube", "wii"):
        # libogc prefixes each vector with its byte length. Verify both
        # the contributing archive member and the entry point after it.
        vector = (r"^ \.text\.(PPCExcptEntryGeneral|PPCExcptEntryFpu)\n"
                  r" +(0x[0-9a-f]+) +(0x[0-9a-f]+) .*/libogc\.a\(exception_asm\.o\)\n"
                  r" +(0x[0-9a-f]+) +\1$")
        for _, base, size, entry in re.findall(vector, text, re.MULTILINE):
            if int(base, 16) + 4 == int(entry, 16):
                words[int(base, 16)] = f"{int(size, 16) - 4:08x}"
    return words


def scan(path, target, tool, cemu):
    machine, _, option, dialect = PROFILES[target]
    with path.open("rb") as stream:
        header = stream.read(52)
    big = machine == PPC
    order = "big" if big else "little"
    if (len(header) != 52 or header[:6] != b"\x7fELF\x01" + bytes([2 if big else 1])
            or int.from_bytes(header[18:20], order) != machine):
        raise ValueError(f"{path}: expected a {target} ELF32 file")
    # Allegrex VFPU overlaps MIPS64 opcodes. Do not silently reinterpret
    # an object compiled for a different MIPS ISA as console instructions.
    if machine == MIPS and header[39] >> 4 > 1:
        raise ValueError(f"{path}: expected the PSP port's MIPS I/II ISA flags")
    linked = int.from_bytes(header[16:18], order) != 1
    data = linker_data(path.with_suffix(".map"), target) if linked else {}
    counts = collections.Counter()
    findings = {}
    symbol = section = ""
    # -d respects ARM/Thumb/data mapping symbols. -D would decode literal
    # pools and metadata. -w keeps each encoded instruction on one line.
    cmd = [tool, "-dw", option, dialect, str(path.resolve())]
    with subprocess.Popen(cmd, stdout=subprocess.PIPE, text=True, errors="replace",
                          env=dict(os.environ, LC_ALL="C")) as child:
        for line in child.stdout:
            if line.startswith("Disassembly of section "):
                section = line[23:].rstrip(":\n")
                symbol = ""
                continue
            if line.endswith(">:\n"):
                symbol = line.partition("<")[2][:-3]
                continue
            if ":\t" not in line:
                continue
            address, _, body = line.partition(":\t")
            raw, _, asm = body.partition("\t")
            raw = raw.strip()
            if not raw or len(raw) > 11 or not address.strip().isalnum():
                continue
            if target == "wiiu" and section.startswith((".fimport_", ".fexports")):
                counts["data"] += 1
                continue
            parts = asm.split(None, 1)
            if not parts:
                continue
            op = parts[0]
            args = parts[1].strip() if len(parts) == 2 else ""
            level, reason = classify(target, raw, op, args, symbol, linked, cemu)
            if level == "warning" and data.get(int(address, 16)) == raw.replace(" ", ""):
                level, reason = "data", None
            counts[level] += 1
            if reason:
                key = level, reason, raw if level == "warning" else op
                if key not in findings:
                    findings[key] = dict(level=level, reason=reason, section=section,
                                         symbol=symbol, address=address.strip(), raw=raw,
                                         instruction=asm.strip(), count=0)
                findings[key]["count"] += 1
        if child.wait():
            raise ValueError(f"{tool} failed on {path}")
    if machine == PPC:
        check_powerpc_extensions(tool, findings, counts)
    if linked and not counts["instruction"] and not findings:
        raise ValueError(f"{path}: no instructions decoded")
    return dict(file=str(path), linked=linked, counts=dict(counts), findings=list(findings.values()))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("target", choices=PROFILES)
    parser.add_argument("files", nargs="+", type=Path)
    parser.add_argument("--objdump", help="path to the target SDK's objdump")
    parser.add_argument("--cemu-2.6", dest="cemu", action="store_true")
    parser.add_argument("--strict", action="store_true", help="fail on warnings too")
    parser.add_argument("--json", type=Path)
    args = parser.parse_args()
    if args.cemu and args.target != "wiiu":
        parser.error("--cemu-2.6 requires wiiu")
    tool = args.objdump or PROFILES[args.target][1]
    # DS builds have many independent LLVM partitions. Limit concurrent SDK
    # disassemblers and preserve input order in the diagnostic report.
    workers = min(4, os.cpu_count() or 1) if args.target == "nds" else 1
    with ThreadPoolExecutor(max_workers=workers) as pool:
        results = list(pool.map(lambda p: scan(p, args.target, tool, args.cemu), args.files))
    total = collections.Counter()
    for path, result in zip(args.files, results):
        total.update(result["counts"])
        for f in result["findings"]:
            print(f"{path}:{f['section']}@0x{f['address']} {f['symbol']}: {f['level']} "
                  f"{f['reason']} ({f['count']} occurrences, first: {f['raw']} {f['instruction']})",
                  file=sys.stderr)
    print(f"{args.target}: {len(results)} files, {total['instruction']} decoded, "
          f"{total['error']} errors, {total['warning']} warnings")
    if not total["instruction"] and not total["error"] and not total["warning"]:
        raise ValueError("no executable code found in input files")
    if args.json:
        args.json.write_text(json.dumps(dict(target=args.target, cemu_26=args.cemu, files=results,
                                             totals=dict(total)), indent=2) + "\n")
    return int(bool(total["error"] or args.strict and total["warning"]))


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError) as error:
        sys.exit(f"ISA validation failed: {error}")
