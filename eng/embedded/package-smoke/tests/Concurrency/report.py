#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Validate the concurrency benchmark and decode emulator logs or DS memory."""

import argparse
import csv
from pathlib import Path
import re
import struct
import subprocess
import sys

NAMES = ("task", "value_task", "suspend", "nested", "fanout", "capture", "cancel", "frames")
COUNTS = (100000, 100000, 10000, 1000, 100, 10000, 1000, 12000)


def read_ds(memory, elf):
    symbols = subprocess.check_output(["llvm-nm", str(elf)], text=True)
    data = memory.read_bytes()

    def address(name):
        match = re.search(r"^([0-9a-fA-F]+) \w " + name + "$", symbols, re.M)
        if not match:
            raise ValueError(f"Missing symbol {name}")
        offset = int(match[1], 16) - 0x02000000
        if not 0 <= offset < len(data):
            raise ValueError(f"{name} outside DS RAM dump")
        return offset

    result, = struct.unpack_from("<i", data, address("smoke_result"))
    if result != 100:
        raise ValueError(f"DS host returned {result}")
    start = address("benchmarkRows")
    return [row for i in range(16) if any(row := struct.unpack_from("<8i", data, start + i * 32))]


def read_log(path):
    text = path.read_text(errors="replace")
    results = re.findall(r"PackageSmoke (?:result )?(-?\d+)\b", text)
    if results and results[-1] != "100":
        raise ValueError(f"Last host status was {results[-1]}")
    return [tuple(map(int, row.split(","))) for row in re.findall(r"bench,(-?\d+(?:,-?\d+){7})", text)]


def validate(rows, mode, cores):
    rows.sort()
    size = {"async": 8, "scenes": 4, "stress": 2}[mode]
    if [row[0] for row in rows] != list(range(size)):
        raise ValueError("Incomplete or duplicated rows")
    if mode == "async":
        for i, count, checksum, *metrics in rows:
            if count != COUNTS[i] or checksum != 42 * count or min(metrics) < 0:
                raise ValueError(f"Invalid {NAMES[i]} result")
    elif mode == "stress":
        _, cpus, mask, _, count, gc, locks, _ = rows[0]
        if count != 100000 or locks != 392 or not gc or rows[1][1:3] != (32, 100032):
            raise ValueError("Thread, atomic, lock or GC stress failed")
        if not 1 <= cpus <= 3 or not 0 < mask < (1 << cpus) or mask.bit_count() < cores:
            raise ValueError(f"Observed CPU mask {mask:#x} on {cpus} reported processors")
    else:
        if any(row[1:3] != (1200, 864553666) for row in rows):
            raise ValueError("Incorrect scene checksum or frame count")
        if rows[1][4] >= rows[0][4]:
            raise ValueError("Reusing the buffer did not reduce allocations")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("async", "stress", "scenes"))
    parser.add_argument("input", type=Path, help="console log, concurrency.csv or raw DS memory")
    parser.add_argument("--elf", type=Path, help="matching unstripped ELF for DS memory")
    parser.add_argument("--cores", type=int, default=1, choices=(1, 2, 3), help="required distinct CPU IDs in stress")
    args = parser.parse_args()
    rows = read_ds(args.input, args.elf) if args.elf else read_log(args.input)
    validate(rows, args.mode, args.cores)
    writer = csv.writer(sys.stdout, lineterminator="\n")
    if args.mode == "async":
        writer.writerow("workload count checksum ms allocated gen0 pause_us end_heap bytes_per_call".split())
        for i, *values in rows:
            writer.writerow([NAMES[i], *values, values[3] / values[0]])
    else:
        for row in rows:
            writer.writerow(row)


if __name__ == "__main__":
    main()
