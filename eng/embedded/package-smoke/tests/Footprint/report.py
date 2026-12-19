#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Report final linked sizes from a Horizon package-smoke output directory."""

import argparse
from collections import Counter
import csv
import json
from pathlib import Path
import re
import struct

# GNU ld puts long section names on a separate line. Discarded sections
# have address zero. Symbols within the same blob often alias its full size.
INPUT = re.compile(r"^ +\.(text|rodata|data)\.(\S+)\s+0x([0-9a-f]+)\s+0x([0-9a-f]+) +(?:.*[/\\])?app(?:\.\w+)*\.o\s*$", re.M)
OUTPUT = re.compile(r"^\.(text|rodata|data|bss)\s+0x[0-9a-f]+\s+0x([0-9a-f]+)", re.M)
BLOBS = {"__embedded_metadata": "metadata", "__FrozenSegmentStart": "frozen",
         "__OutlinedPreciseVirtualUnwindInfoData": "unwind"}
ASSEMBLIES = {"S_P_CoreLib": "System.Private.CoreLib", "S_P_TypeLoader": "System.Private.TypeLoader",
              "S_P_Reflection_Execution": "System.Private.Reflection.Execution",
              "S_P_StackTraceMetadata": "System.Private.StackTraceMetadata",
              "System_Text_Json": "System.Text.Json", "System_Console": "System.Console",
              "Internal_CompilerGenerated": "compiler"}
NAMESPACES = ("System_Collections_Generic", "System_Collections_Concurrent", "System_Globalization",
              "System_Reflection", "System_Threading", "System_Text", "System_Numerics", "System_IO",
              "System_Runtime", "System_Collections", "Internal_Runtime", "Internal_Metadata")


def identify(name):
    # These are estimates based on ILC mangling. Preserve the full symbol.
    owner = name.removeprefix("<Boxed>").split("<", 1)[0].split("__", 1)[0]
    assembly = "other"
    for prefix, label in ASSEMBLIES.items():
        if owner.startswith(prefix + "_"):
            assembly = label
            owner = owner[len(prefix) + 1:]
            break
    namespace = next((p.replace("_", ".") for p in NAMESPACES if owner.startswith(p + "_")), "other")
    return assembly, namespace, owner


def summarize(directory):
    text = (directory / "app.map").read_text(errors="replace")
    result = {key: int(size, 16) for key, size in OUTPUT.findall(text)}
    result["package"] = (directory / "app.3dsx").stat().st_size
    result.update(managed_text=0, generic_text=0, helper_text=0, frozen=0, metadata=0, unwind=0)
    groups = {key: Counter() for key in ("assembly", "namespace", "type", "method", "generic", "helper")}
    bodies = Counter()
    # Read linked bytes (including resolved relocations) from the ELF32 program headers.
    image = (directory / "app.elf").read_bytes()
    if image[:6] != b"\x7fELF\x01\x01":
        raise ValueError("Expected little-endian ELF32")
    offset, = struct.unpack_from("<I", image, 28)
    stride, count = struct.unpack_from("<HH", image, 42)
    segments = [struct.unpack_from("<8I", image, offset + i * stride) for i in range(count)]
    for kind, symbol, addr, size in INPUT.findall(text):
        addr, size = int(addr, 16), int(size, 16)
        if not addr or not size:
            continue
        if kind != "text":
            if symbol in BLOBS:
                result[BLOBS[symbol]] += size
            continue
        result["managed_text"] += size
        symbol = re.sub(r"^(hot|unlikely|startup)\.", "", symbol)
        assembly, namespace, owner = identify(symbol)
        groups["assembly"][assembly] += size
        groups["namespace"][namespace] += size
        groups["type"][assembly + "/" + owner] += size
        groups["method"][symbol] += size
        if "<" in symbol.removeprefix("<Boxed>"):
            result["generic_text"] += size
            groups["generic"][symbol] += size
        if assembly == "compiler" or symbol.startswith(("<Boxed>", "__")) or "__<unbox>" in symbol:
            result["helper_text"] += size
            groups["helper"][symbol] += size
        for tag, pos, start, _, length, _, _, _ in segments:
            if tag == 1 and start <= addr and addr + size <= start + length:
                at = pos + addr - start
                bodies[image[at:at + size]] += 1
                break
        else:
            raise ValueError(f"Unmapped code at {addr:x}")
    if not result["managed_text"] or result["managed_text"] > result["text"]:
        raise ValueError("Unexpected map format or overlapping input sections")
    result["repeated_bytes"] = sum(len(code) * (n - 1) for code, n in bodies.items())
    return result, groups


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--baseline", type=Path, help="Previous report JSON")
    parser.add_argument("--max-bytes", type=int)
    args = parser.parse_args()
    sizes, groups = summarize(args.directory)
    report = {"bytes": sizes}
    for name in ("footprint", "game"):
        path = args.directory / (name + ".csv")
        if path.exists():
            with path.open(newline="") as source:
                report[name] = list(csv.DictReader(source))
            if not report[name] or (name == "footprint" and [row.get("result") for row in report[name]] != ["100"]):
                raise ValueError(f"Missing or unsuccessful benchmark in {path}")
    if args.baseline:
        previous = json.loads(args.baseline.read_text())
        report["delta"] = {key: value - previous["bytes"][key] for key, value in sizes.items()}
        for name in ("footprint", "game"):
            if name in report and name in previous:
                deltas = []
                for row, old in zip(report[name], previous[name], strict=True):
                    if any(row.get(k) != old.get(k) for k in ("mode", "frames", "hash", "result")):
                        raise ValueError("Workload result differs from baseline")
                    deltas.append({k: int(v) - int(old[k]) for k, v in row.items() if k != "source"})
                report[name + "_delta"] = deltas
    with (args.directory / "symbols.csv").open("w", newline="") as stream:
        writer = csv.writer(stream)
        writer.writerow(["group", "symbol", "bytes"])
        for kind, table in groups.items():
            for symbol, size in table.most_common():
                writer.writerow([kind, symbol, size])
    (args.directory / "size.json").write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps(sizes))
    if args.max_bytes is not None and sizes["package"] > args.max_bytes:
        raise SystemExit("Package exceeds size budget")


if __name__ == "__main__":
    main()
