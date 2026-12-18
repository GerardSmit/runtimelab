# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

import importlib.util
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from io import StringIO

source = Path(__file__).resolve().parents[1] / "validate-instructions.py"
spec = importlib.util.spec_from_file_location("validator", source)
isa = importlib.util.module_from_spec(spec)
spec.loader.exec_module(isa)


class InstructionTests(unittest.TestCase):
    def check(self, expected, target, raw, op, args="", symbol="", linked=False, cemu=False):
        level, _ = isa.classify(target, raw, op, args, symbol, linked, cemu)
        self.assertEqual(expected, level)

    def test_optional_arm_extensions(self):
        self.check("error", "nds", "e730f211", "@", "<UNDEFINED> instruction: 0xe730f211")
        self.check("error", "vita", "fbb1 f0f2", "udiv")
        self.check("error", "nds-service", "e16f0f11", "clz")
        self.check("instruction", "nds", "e16f0f11", "clz")
        self.check("error", "horizon", "f2220844", "vadd.i32", "q0, q1, q2")
        self.check("instruction", "vita", "f2220844", "vadd.i32", "q0, q1, q2")
        self.check("instruction", "horizon", "ed2d8b02", "vpush", "{d8}")
        self.check("instruction", "horizon", "ed9f0ac4", "vldr", "s0, [pc, #784] @ d28 <method>")
        self.check("data", "nds", "e730f211", ".word", "0xe730f211")

    def test_unwind_exception_is_specific_to_linked_sdk_code(self):
        item = ("horizon", "ecd00b20", "vldmia", "r0, {d16-d31}")
        self.check("error", *item, "application", True)
        name = "__gnu_Unwind_Restore_VFP_D_16_to_31"
        self.check("error", *item, name)
        self.check("warning", *item, name, True)

    def test_emulator_is_separate_from_hardware(self):
        self.check("instruction", "wiiu", "4e 94 31 c2", "crnand")
        self.check("error", "wiiu", "4e 94 31 c2", "crnand", cemu=True)

    def test_wrong_elf_and_mips64(self):
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / "app.o"
            header = bytearray(52)
            header[:6] = b"\x7fELF\x01\x01"
            header[18] = isa.MIPS
            header[39] = 0x60
            path.write_bytes(header)
            for target in ("nds", "psp", "wii"):
                with self.assertRaises(ValueError):
                    isa.scan(path, target, "unused", False)

    def test_only_redecode_words_rejected_by_powerpc_dialect(self):
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / "app.elf"
            header = bytearray(52)
            header[:6] = b"\x7fELF\x01\x02"
            header[19] = isa.PPC
            path.write_bytes(header)
            with patch.object(isa.subprocess, "Popen") as process, patch.object(
                    isa.subprocess, "check_output", return_value="   0:\t10 22 18 00 \tvaddubm v1,v2,v3\n"):
                child = process.return_value.__enter__.return_value
                child.wait.return_value = 0
                child.stdout = StringIO(
                    "Disassembly of section .text:\n00000000 <demo>:\n"
                    "   0:\t10 22 18 2a \tps_add f1,f2,f3\n"
                    "   4:\t10 22 18 00 \t.long 0x10221800\n"
                    "Disassembly of section .fimport_coreinit:\n"
                    "   8:\t10 22 18 00 \t.long 0x10221800\n")
                result = isa.scan(path, "wiiu", "objdump", False)
                self.assertEqual(1, result["counts"]["instruction"])
                self.assertEqual(1, result["counts"]["error"])
                self.assertEqual(1, result["counts"]["data"])
                self.assertEqual("demo", result["findings"][0]["symbol"])


if __name__ == "__main__":
    unittest.main()
