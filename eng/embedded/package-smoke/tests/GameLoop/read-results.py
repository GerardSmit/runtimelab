# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Validate GameLoop records and write CSV. Accept either game.bin or DS main RAM with --map."""

import argparse
import csv
from pathlib import Path
import re
import struct
import sys

FIELDS = (
    "mode frames hash allocated_bytes live_bytes sampled_heap_bytes gen0 gen1 gen2 "
    "elapsed_ms worst_ms over_16ms worst_gc_tick_ms window_bytes committed_bytes "
    "malloc_used_bytes arena_bytes platform_used_bytes sampled_commit_bytes sampled_process_bytes"
).split()
ROW = struct.Struct("<20i")


def address(link_map, name):
    for line in link_map.read_text(errors="replace").splitlines():
        parts = line.split()
        if len(parts) == 2 and parts[1] == name:
            return int(parts[0], 16) - 0x02000000
    raise ValueError(f"{name} missing from link map")


def read_rows(path, link_map):
    log = path.with_name("emu.log")
    if log.exists():
        errors = r"PowerOff|data abort|prefetch abort|unmapped (Read|Write)|Unknown GetPhysicalPointer|Fatal Error"
        failure = re.search(errors, log.read_text(errors="replace"), re.IGNORECASE)
        if failure:
            raise ValueError(f"{failure.group()} in {log}")
    data = path.read_bytes()
    if link_map:
        if struct.unpack_from("<i", data, address(link_map, "smoke_result"))[0] != 100:
            raise ValueError("DS run did not finish successfully")
        offset = address(link_map, "game_rows")
        data = data[offset:offset + 5 * ROW.size]
    if len(data) != 5 * ROW.size:
        raise ValueError("expected five complete records")
    rows = list(ROW.iter_unpack(data))
    for mode, row in enumerate(rows):
        if row[0] != mode or row[1] <= 0 or row[1:3] != rows[0][1:3]:
            raise ValueError(f"missing or divergent game state in mode {mode}")
        if mode in (2, 3) and (row[3] or any(row[6:9])):
            raise ValueError(f"allocation or collection in mode {mode}")
    if rows[4][1] >= 1200 and not rows[4][6]:
        raise ValueError("stress run did not collect")
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("files", nargs="+", type=Path)
    parser.add_argument("--map", type=Path, help="DS linker map for a raw main RAM dump")
    args = parser.parse_args()
    writer = csv.writer(sys.stdout, lineterminator="\n")
    writer.writerow(["source", *FIELDS])
    for path in args.files:
        try:
            for row in read_rows(path, args.map):
                writer.writerow([path, *row])
        except (ValueError, OSError, struct.error) as error:
            parser.error(f"{path} - {error}")


if __name__ == "__main__":
    main()
