# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

import importlib.util
from pathlib import Path
import struct
import tempfile
import unittest
from unittest.mock import patch
from io import StringIO

source = Path(__file__).resolve().parents[1] / "validate-instructions.py"
spec = importlib.util.spec_from_file_location("validator", source)
isa = importlib.util.module_from_spec(spec)
spec.loader.exec_module(isa)

spec = importlib.util.spec_from_file_location("unwind", Path(__file__).with_name("specialize-arm-unwind.py"))
unwind = importlib.util.module_from_spec(spec)
spec.loader.exec_module(unwind)


class InstructionTests(unittest.TestCase):
    def check(self, expected, target, raw, op, args="", symbol="", linked=False, cemu=False):
        level, _ = isa.classify(target, raw, op, args, symbol, linked, cemu)
        self.assertEqual(expected, level)

    def test_optional_arm_extensions(self):
        self.check("error", "nds", "e730f211", "@", "<UNDEFINED> instruction: 0xe730f211")
        self.check("error", "vita", "fbb1 f0f2", "udiv")
        self.check("error", "nds-service", "e16f0f11", "clz")
        self.check("error", "wince", "e1c800d0", "ldrd", "r0, [r8]")
        self.check("instruction", "nds", "e16f0f11", "clz")
        self.check("error", "horizon", "f2220844", "vadd.i32", "q0, q1, q2")
        self.check("instruction", "vita", "f2220844", "vadd.i32", "q0, q1, q2")
        self.check("instruction", "horizon", "ed2d8b02", "vpush", "{d8}")
        self.check("instruction", "horizon", "ed9f0ac4", "vldr", "s0, [pc, #784] @ d28 <method>")
        self.check("data", "nds", "e730f211", ".word", "0xe730f211")

    def test_unavailable_registers_are_errors_even_in_libgcc(self):
        item = ("horizon", "ecd00b20", "vldmia", "r0, {d16-d31}")
        self.check("error", *item, "application", True)
        name = "__gnu_Unwind_Restore_VFP_D_16_to_31"
        self.check("error", *item, name)
        self.check("error", *item, name, True)
        self.check("error", "nds", "ec900b20", "vldmia", "r0, {d0-d15}")
        self.check("instruction", "horizon", "ec900b20", "vldmia", "r0, {d0-d15}")
        self.check("error", "horizon", "ecf00102", "ldcl", "1, cr0, [r0], #8")

    def test_only_linker_proven_data(self):
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / "app.map"
            self.assertEqual({}, isa.linker_data(path, "nds"))
            path.write_text(
                " *fill*         0x0209257a        0x6 ff\n"
                " *fill*         0x02092582        0x2 ff\n"
                " *fill*         0x80123aac        0x4 00000000\n"
                " .text.PPCExcptEntryGeneral\n"
                "                0x80181120       0x60 /lib/libogc.a(exception_asm.o)\n"
                "                0x80181124                PPCExcptEntryGeneral\n")
            self.assertEqual({0x0209257a: "ffffffff"}, isa.linker_data(path, "nds"))
            self.assertEqual({0x80123aac: "00000000", 0x80181120: "0000005c"},
                             isa.linker_data(path, "wii"))
            path.write_text(path.read_text().replace("80181124", "80181128"))
            self.assertNotIn(0x80181120, isa.linker_data(path, "wii"))

    def test_unwind_branches_and_layout_guards(self):
        for target in ("nds", "horizon"):
            image = bytearray()
            symbols = {"abort": 0x100}
            for name, words in unwind.unsupported("nds"):
                symbols[name] = 0x200 + len(image)
                image.extend(struct.pack(f"<{len(words) + 1}I", *words, 0xe12fff1e))
            original = bytes(image)
            unwind.specialize(image, target, symbols, 0x200, len(image), 0)
            for name, address in symbols.items():
                if name == "abort":
                    continue
                offset = address - 0x200
                if target == "horizon" and name.endswith(("_VFP", "_VFP_D")):
                    self.assertEqual(original[offset:offset + 8], image[offset:offset + 8])
                else:
                    branch, = struct.unpack_from("<I", image, offset)
                    self.assertEqual(0xea, branch >> 24)
                    self.assertEqual(0x100, address + 8 + ((branch & 0xffffff) - (1 << 24)) * 4)
            unwind.specialize(image, target, symbols, 0x200, len(image), 0)
            image[symbols["__gnu_Unwind_Save_WMMXC"] - 0x200] ^= 1
            with self.assertRaises(ValueError):
                unwind.specialize(image, target, symbols, 0x200, len(image), 0)
            with self.assertRaises(ValueError):
                unwind.specialize(bytearray(original), target, dict(symbols, abort=0x101),
                                  0x200, len(image), 0)

    def test_unwinder_is_found_in_linux_and_windows_maps(self):
        code = bytearray()
        symbols = {"abort": 0x100}
        for name, words in unwind.unsupported("nds"):
            symbols[name] = 0x200 + len(code)
            code.extend(struct.pack(f"<{len(words) + 1}I", *words, 0xe12fff1e))
        header = bytearray(52)
        header[:6] = b"\x7fELF\x01\x01"
        header[16:20] = b"\x02\x00\x28\x00"
        struct.pack_into("<I", header, 32, 52 + len(code))
        struct.pack_into("<HH", header, 46, 40, 1)
        section = struct.pack("<10I", 0, 1, 6, 0x200, 52, len(code), 0, 0, 4, 0)
        original = bytes(header + code + section)
        expected = bytearray(original)
        unwind.specialize(expected, "nds", symbols, 0x200, len(code), 52)
        listing = "".join(f"  1: {address:08x} 4 FUNC GLOBAL DEFAULT 1 {name}\n"
                          for name, address in symbols.items())
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / "app.elf"
            for library in ("/opt/devkitpro/devkitARM/lib/gcc/arm-none-eabi/16.1.0/libgcc.a",
                            r"c:/devkitpro/devkitarm/bin/../lib/gcc/arm-none-eabi/16.1.0\libgcc.a"):
                with self.subTest(library=library), patch.object(
                        unwind.subprocess, "check_output", return_value=listing):
                    path.write_bytes(original)
                    path.with_suffix(".map").write_text(
                        f" .text          0x00000200 {len(code):#10x} {library}(libunwind.o)\n")
                    unwind.prepare(path, "nds", "readelf")
                    self.assertEqual(expected, path.read_bytes())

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
