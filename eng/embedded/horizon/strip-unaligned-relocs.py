#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Prepares a Horizon (Nintendo 3DS) ELF that contains NativeAOT-LLVM code for 3dsxtool.
#
# Thumb BL instructions can start on a halfword boundary. The linker resolves their PC-relative
# displacement, so their relocation records are unnecessary even if the image moves. Reject all other
# unaligned relocations instead of relying on the loader mapping the image at a fixed address.
#
# Usage: strip-unaligned-relocs.py [--thumb-only] <file.elf>   (edits the file in place)

import argparse
import struct
import sys

SHT_REL = 9
SHF_ALLOC = 0x2
SHF_EXECINSTR = 0x4
R_ARM_THM_CALL = 10


def main(path):
    with open(path, "r+b") as f:
        image = bytearray(f.read())
        if image[:4] != b"\x7fELF" or image[4] != 1 or image[5] != 1:
            sys.exit(f"{path}: not a little-endian ELF32 file")

        shoff, = struct.unpack_from("<I", image, 0x20)
        shentsize, shnum = struct.unpack_from("<HH", image, 0x2E)

        def section(index):
            return struct.unpack_from("<10I", image, shoff + index * shentsize)

        stripped = 0
        for index in range(shnum):
            _, sh_type, _, _, sh_offset, sh_size, _, sh_info, _, sh_entsize = section(index)
            if sh_type != SHT_REL or section(sh_info)[2] & SHF_ALLOC == 0:
                continue
            for entry in range(sh_offset, sh_offset + sh_size, sh_entsize):
                r_offset, r_info = struct.unpack_from("<II", image, entry)
                if r_offset & 3:
                    if not (r_offset % 4 == 2 and (r_info & 0xFF) == R_ARM_THM_CALL
                            and section(sh_info)[2] & SHF_EXECINSTR):
                        sys.exit(f"{path}: unexpected unaligned relocation type {r_info & 0xFF} at {r_offset:#x}")
                    # 3dsxtool skips a relocation outside of its section; R_ARM_NONE marks it as unused.
                    struct.pack_into("<II", image, entry, 0, 0)
                    stripped += 1

        if stripped:
            f.seek(0)
            f.write(image)
    print(f"{path}: removed {stripped} resolved Thumb call relocations")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    # Older package scripts pass this flag. Thumb calls are now the only supported case.
    parser.add_argument("--thumb-only", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("elf")
    args = parser.parse_args()
    main(args.elf)
