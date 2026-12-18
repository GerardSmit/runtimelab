#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Tests strip-unaligned-relocs.py on a small ELF32 file that the test builds in memory.
#
# Usage: python3 -I test_strip_unaligned_relocs.py

import os
import struct
import subprocess
import sys
import tempfile
import unittest

SHT_PROGBITS = 1
SHT_REL = 9
SHF_ALLOC = 0x2
R_ARM_NONE = 0
R_ARM_ABS32 = 2

SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "strip-unaligned-relocs.py")


def rel(offset, rel_type):
    return struct.pack("<II", offset, (5 << 8) | rel_type)


def build_elf(alloc_rels, other_rels, flags_alloc=SHF_ALLOC):
    """Sections: 0 null, 1 .data (alloc), 2 .rel.data, 3 .debug (not alloc), 4 .rel.debug."""
    data = bytes(range(32))
    debug = bytes(range(100, 132))
    contents = [b"", data, b"".join(alloc_rels), debug, b"".join(other_rels)]
    flags = [0, flags_alloc, 0, 0, 0]
    types = [0, SHT_PROGBITS, SHT_REL, SHT_PROGBITS, SHT_REL]
    infos = [0, 0, 1, 0, 3]

    body = bytearray(b"\0" * 52)
    offsets = []
    for content in contents:
        offsets.append(len(body))
        body += content
    body += b"\0" * (-len(body) % 4)
    shoff = len(body)
    for i, content in enumerate(contents):
        entsize = 8 if types[i] == SHT_REL else 0
        body += struct.pack("<10I", 0, types[i], flags[i], 0, offsets[i], len(content), 0, infos[i], 4, entsize)

    ident = b"\x7fELF" + bytes([1, 1, 1]) + b"\0" * 9
    struct.pack_into("<16sHHIIIIIHHHHHH", body, 0, ident, 1, 40, 1, 0, 0, shoff, 0, 52, 0, 0, 40, len(contents), 0)
    return bytes(body), offsets, contents


class StripUnalignedRelocsTest(unittest.TestCase):
    def run_script(self, image, *options):
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "test.elf")
            with open(path, "wb") as f:
                f.write(image)
            result = subprocess.run([sys.executable, "-I", SCRIPT, *options, path], capture_output=True, text=True)
            with open(path, "rb") as f:
                return result, f.read()

    def test_only_unaligned_relocations_of_alloc_sections_are_dropped(self):
        alloc = [rel(0, R_ARM_ABS32), rel(5, R_ARM_ABS32), rel(8, R_ARM_ABS32)]
        other = [rel(6, R_ARM_ABS32), rel(8, R_ARM_ABS32)]
        image, offsets, _ = build_elf(alloc, other)

        result, edited = self.run_script(image)

        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("dropped 1 unaligned relocations", result.stdout)
        expected = bytearray(image)
        # The second relocation of .rel.data is the unaligned one.
        struct.pack_into("<II", expected, offsets[2] + 8, 0, R_ARM_NONE)
        self.assertEqual(edited, bytes(expected))
        self.assertEqual(struct.unpack_from("<II", edited, offsets[2] + 8), (0, 0))
        # The aligned relocation of the same section and the relocations of the non-alloc section are unchanged.
        self.assertEqual(edited[offsets[2]:offsets[2] + 8], alloc[0])
        self.assertEqual(edited[offsets[2] + 16:offsets[2] + 24], alloc[2])
        self.assertEqual(edited[offsets[4]:offsets[4] + 16], b"".join(other))

    def test_no_unaligned_relocations_leaves_the_file_unchanged(self):
        image, _, _ = build_elf([rel(0, R_ARM_ABS32), rel(4, R_ARM_ABS32)], [rel(2, R_ARM_ABS32)])
        result, edited = self.run_script(image)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("dropped 0 unaligned relocations", result.stdout)
        self.assertEqual(edited, image)

    def test_thumb_only_accepts_halfword_calls_and_rejects_unaligned_pointers(self):
        execute = SHF_ALLOC | 4
        call = rel(2, 10)  # R_ARM_THM_CALL
        image, offsets, _ = build_elf([call, rel(8, R_ARM_ABS32)], [], execute)
        result, edited = self.run_script(image, "--thumb-only")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(edited[offsets[2]:offsets[2] + 16], bytes(8) + rel(8, R_ARM_ABS32))

        for entries, flags in (([call, rel(6, R_ARM_ABS32)], execute), ([call], SHF_ALLOC), ([rel(1, 10)], execute)):
            image, _, _ = build_elf(entries, [], flags)
            result, edited = self.run_script(image, "--thumb-only")
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("unexpected unaligned relocation", result.stderr)
            self.assertEqual(edited, image)

    def test_rejects_files_that_are_not_elf32_little_endian(self):
        result, edited = self.run_script(b"not an elf file" * 8)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("not a little-endian ELF32 file", result.stderr)
        self.assertEqual(edited, b"not an elf file" * 8)


if __name__ == "__main__":
    unittest.main()
