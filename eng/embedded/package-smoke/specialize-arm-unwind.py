#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Specialize the linked devkitARM libgcc unwinder for DS and 3DS."""

import argparse
from pathlib import Path
import re
import struct
import subprocess


def unsupported(target):
    # libunwind.o puts the core register restore and all optional coprocessor
    # helpers in one .text section. --gc-sections cannot split them. Keep
    # D0-D15 on ARM11 and all core register and EHABI entry points intact.
    for action, load in (("Save", 0), ("Restore", 1 << 20)):
        prefix = "__gnu_Unwind_" + action + "_"
        if target == "nds":
            yield prefix + "VFP", [0xec800b21 | load]
            yield prefix + "VFP_D", [0xec800b20 | load]
        yield prefix + "VFP_D_16_to_31", [0xecc00b20 | load]
        yield prefix + "WMMXD", [0xece00102 | load | (i << 12) for i in range(16)]
        yield prefix + "WMMXC", [0xfca08101 | load | (i << 12) for i in range(8, 12)]


def specialize(image, target, symbols, start, size, file_offset):
    # An EH descriptor requesting nonexistent registers is invalid on this
    # console. Fail explicitly instead of executing an illegal instruction or
    # pretending to have restored the registers. A PC-relative ARM tail branch
    # preserves the image layout and requires no new 3DS relocations.
    abort = symbols["abort"]
    for name, instructions in unsupported(target):
        address = symbols[name]
        offset = file_offset + address - start
        expected = instructions + [0xe12fff1e]  # bx lr
        delta = abort - (address + 8)
        if (address % 4 or delta % 4 or not -(1 << 25) <= delta < (1 << 25)
                or address < start or address + 4 * len(expected) > start + size
                or offset < 0 or offset + 4 * len(expected) > len(image)):
            raise ValueError(f"unexpected ARM layout for {name}")
        current = list(struct.unpack_from(f"<{len(expected)}I", image, offset))
        replacement = [0xea000000 | ((delta >> 2) & 0xffffff)] + [0xe1a00000] * (len(instructions) - 1)
        if current == replacement + [0xe12fff1e]:
            continue
        if current != expected:
            raise ValueError(f"unexpected libgcc instruction sequence in {name}")
        struct.pack_into(f"<{len(replacement)}I", image, offset, *replacement)


def prepare(path, target, readelf):
    image = bytearray(path.read_bytes())
    if image[:6] != b"\x7fELF\x01\x01" or image[16:20] != b"\x02\x00\x28\x00":
        raise ValueError("expected little-endian ARM ELF32 executable")
    link_map = path.with_suffix(".map").read_text(errors="replace")
    member = re.search(r"^ \.text +(0x[0-9a-f]+) +(0x[0-9a-f]+) .*[/\\]libgcc\.a\(libunwind\.o\)$",
                       link_map, re.MULTILINE)
    if not member:
        return  # No libgcc unwind object. Validation still checks the image.
    start, size = (int(value, 16) for value in member.groups())
    listing = subprocess.check_output([readelf, "-Ws", str(path)], text=True)
    symbols = {}
    for line in listing.splitlines():
        fields = line.split()
        if len(fields) == 8 and fields[3:5] == ["FUNC", "GLOBAL"] and fields[6].isdigit():
            symbols[fields[7]] = int(fields[1], 16)
    # Locate the executable section by VMA. DS link and load addresses differ.
    shoff, = struct.unpack_from("<I", image, 32)
    stride, count = struct.unpack_from("<HH", image, 46)
    for index in range(count):
        kind, flags, base, offset, length = struct.unpack_from("<5I", image, shoff + index * stride + 4)
        if kind == 1 and flags & 4 and base <= start and start + size <= base + length:
            specialize(image, target, symbols, start, size, offset + start - base)
            path.write_bytes(image)
            return
    raise ValueError("libunwind.o is outside executable code")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("target", choices=("nds", "horizon"))
    parser.add_argument("elf", type=Path)
    parser.add_argument("--readelf", default="arm-none-eabi-readelf")
    args = parser.parse_args()
    prepare(args.elf, args.target, args.readelf)
