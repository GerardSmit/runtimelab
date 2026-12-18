#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Prepares a Horizon (Nintendo 3DS) ELF that contains NativeAOT-LLVM code for 3dsxtool.
#
# Stack trace mappings include packed unwind and EH data with potentially unaligned pointers. The
# 3dsx format can only relocate aligned words and 3dsxtool rejects the ELF. The 3dsx loaders map the segments
# at their link addresses (the code at 0x00100000, each segment page aligned after the previous one), so the
# linked value of such a pointer is already the right one. This drops the unaligned relocations of loadable
# sections, which keeps those values, and leaves all other relocations to 3dsxtool.
#
# Thumb BL instructions can start on a halfword boundary. The linker resolves their PC-relative
# displacement, so their relocation records are unnecessary even if the image moves. Use --thumb-only
# for images without stack trace data to catch regressions in the alignment of EH pointers.
#
# Usage: strip-unaligned-relocs.py [--thumb-only] <file.elf>   (edits the file in place)

import argparse
import struct
import sys

SHT_REL = 9
SHF_ALLOC = 0x2
SHF_EXECINSTR = 0x4
R_ARM_THM_CALL = 10


def main(path, thumb_only):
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
                    if thumb_only and not (r_offset % 4 == 2 and (r_info & 0xFF) == R_ARM_THM_CALL
                                           and section(sh_info)[2] & SHF_EXECINSTR):
                        sys.exit(f"{path}: unexpected unaligned relocation type {r_info & 0xFF} at {r_offset:#x}")
                    # 3dsxtool skips a relocation outside of its section; R_ARM_NONE marks it as unused.
                    struct.pack_into("<II", image, entry, 0, 0)
                    stripped += 1

        if stripped:
            f.seek(0)
            f.write(image)
    if thumb_only:
        print(f"{path}: removed {stripped} resolved Thumb call relocations")
    else:
        print(f"{path}: dropped {stripped} unaligned relocations")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--thumb-only", action="store_true", help="reject unaligned relocations except Thumb calls")
    parser.add_argument("elf")
    args = parser.parse_args()
    main(args.elf, args.thumb_only)
