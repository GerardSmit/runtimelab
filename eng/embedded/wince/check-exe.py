#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Check what Windows CE reads of a published program: the PE headers, the entry point and the imported functions."""

from pathlib import Path
import re
import struct
import sys


def check(condition, message):
    if not condition:
        sys.exit(f"error: {message}")


def main():
    data = Path(sys.argv[1]).read_bytes()
    # The ordinals that all versions of coredll.dll since Windows CE 4.2 have.
    imports = (Path(__file__).parent / "sdk/imports.inc").read_text()
    known = {int(ordinal) for ordinal in re.findall(r"^\s+import\s+\w+, (\d+)", imports, re.MULTILINE)}

    def words(offset, count=1):
        return struct.unpack_from(f"<{count}I", data, offset)

    def shorts(offset, count=1):
        return struct.unpack_from(f"<{count}H", data, offset)

    header, = words(0x3c)
    check(data[:2] == b"MZ" and data[header:header + 4] == b"PE\0\0", "not a PE file")
    machine, = shorts(header + 4)
    check(machine == 0x1c0, f"the machine type is {machine:#x}")
    optional = header + 24
    entry, = words(optional + 16)
    base, = words(optional + 28)
    check(base == 0x10000, f"the image base is {base:#x}")
    check(shorts(optional + 40, 2) == (4, 20), "the version of the operating system is not 4.20")
    check(shorts(optional + 48, 2) == (4, 20), "the version of the subsystem is not 4.20")
    check(shorts(optional + 68) == (9,), "the subsystem is not Windows CE")

    # Windows CE starts a program in ARM state when the address is even. File offsets and addresses are equal here. An
    # ARM instruction that always runs has the condition 0xe.
    check(entry % 4 == 0 and words(entry)[0] >> 28 == 0xe, f"no ARM code at the entry point {entry:#x}")

    directory, = words(optional + 104)
    lookup, _, _, name, _ = words(directory, 5)
    check(words(directory + 20, 5) == (0,) * 5, "more than one imported library")
    library = data[name:data.index(b"\0", name)].decode()
    check(library.lower() == "coredll.dll", f"imports {library}")
    ordinals = []
    while (value := words(lookup + 4 * len(ordinals))[0]) != 0:
        check(value >> 16 == 0x8000 and value & 0xffff in known, f"unknown import {value:#x}")
        ordinals.append(value & 0xffff)
    check(ordinals, "no imports")
    print(f"{sys.argv[1]}: {len(ordinals)} imports of coredll.dll, entry point {entry:#x}")


if __name__ == "__main__":
    main()
