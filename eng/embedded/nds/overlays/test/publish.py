# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Publish the Entities test with the code overlay cache, and check the diagnostics.

Usage: publish.py <OUT of a publish of Entities> <packages> [unittest arguments]
"""

import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
PUBLISH = HERE.parents[2]/'package-smoke'/'publish.sh'
PLANNER = HERE.parents[2]/'overlays'/'planner.py'
RULES = HERE.parents[2]/'overlays'/'test'


# The cross tools of devkitPro, for the object and the packagers that this test runs itself.
os.environ['PATH'] = os.pathsep.join([os.path.join(os.environ['DEVKITPRO'], 'devkitARM', 'bin'),
                                      os.path.join(os.environ['DEVKITPRO'], 'tools', 'bin'), os.environ['PATH']])


class Publish(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.temp = Path(temp.name)
        self.out = OUT/'native'
        self.rom = OUT/'app.nds'
        self.rules = self.temp/'rules.json'
        self.config = json.loads((RULES/'entities.json').read_text())
        self.rules.write_text(json.dumps(self.config))

    def publish(self, mode, error=None, **options):
        before = self.rom.read_bytes() if self.rom.exists() else None
        env = dict(os.environ, OUT=str(OUT), OVERLAY_MODE=mode, ISA_STRICT='ON',
                   NDS_DRIVER='', NDS_NITROFS='', NDS_WINDOW_KB='', NDS_ROM_FILENAME='',
                   OVERLAY_RULES=str(self.rules), CONCURRENCY='OFF', SMOKE_THREAD_STRESS='OFF',
                   NDS_RUNTIME_RESERVE='16384', NDSTOOL='', SMOKE_LINKER_ARGS='')
        env.update(options)
        result = subprocess.run(['bash', PUBLISH, 'nds', PACKAGES, 'Entities'], env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        self.assertEqual(bool(result.returncode), bool(error), result.stdout)
        if error:
            self.assertIn(error, result.stdout)
        if error or mode == 'Plan':
            self.assertTrue((before is None and not self.rom.exists()) or
                            (before is not None and before == self.rom.read_bytes()))
        else:
            self.assertGreater(self.rom.stat().st_size, 0x4000)

    def reject(self, code, *args):
        result = subprocess.run([sys.executable, PLANNER, '--target', 'nds', *args], cwd=self.out,
                                capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(code, result.stderr)

    def test_planning(self):
        self.publish('Plan')
        self.publish('Overlay', 'OVL190', NDS_ROM_FILENAME='../app.nds')
        self.publish('Overlay', 'OVL150', CONCURRENCY='ON')
        self.publish('Plan', 'OVL150', SMOKE_THREAD_STRESS='ON')
        for error, changes in [
            ('OVL110', dict(reserve=4000000)),
            ('OVL120', dict(slots=1)),
            ('OVL121', dict(preload=['first', 'second'])),
            ('OVL122', dict(bytes=1024, banks={**self.config['banks'], 'ctor': ['Entities_Entities_Group___ctor']})),
            ('OVL130', dict(banks={'missing': ['absent_method']})),
            ('OVL140', dict(bytes=32)),
            ('OVL160', dict(noIo=['visitor'], preload=['visitor'])),
        ]:
            with self.subTest(error=error):
                self.rules.write_text(json.dumps({**self.config, **changes}))
                self.publish('Overlay', error)

    def test_link_overflow(self):
        pad = self.temp/'pad.o'
        subprocess.run(['arm-none-eabi-gcc', '-c', '-x', 'assembler', '-o', pad, '-'],
                       check=True, text=True,
                       input='.section .rodata.pad,"aR",%progbits\n.space 2900000\n')
        self.publish('Static', 'OVL100', SMOKE_LINKER_ARGS=f'"{pad}"')

    def test_static(self):
        tool = self.temp/'broken'
        tool.write_text('#!/bin/sh\nprintf partial > "$2"\n')
        tool.chmod(0o755)
        self.publish('Static', 'OVL100', NDSTOOL=str(tool))
        self.publish('Static')
        self.publish('Static', 'OVL110', NDS_WINDOW_KB='865')
        self.publish('Static', 'OVL110', NDS_WINDOW_KB='4096')
        self.publish('Static', 'OVL110', NDS_RUNTIME_RESERVE='4000000')
        tool.write_text(tool.read_text() + 'echo interrupted >&2\nexit 1\n')
        self.publish('Static', 'interrupted', NDSTOOL=str(tool))
        elf = (self.out/'app.elf').read_bytes()
        (self.out/'bad.elf').write_bytes(elf.replace(b'__stacksize__', b'__stackgone__'))
        self.reject('OVL180', 'budget', '--reserve', '16384', 'bad.elf')

    def test_overlay(self):
        self.publish('Overlay')
        self.publish('Plan')
        plan = self.out/'banks'/'plan.json'
        report = json.loads(plan.read_text())
        del report['colors']
        plan.write_text(json.dumps(report))
        self.reject('OVL170', 'pack', '--out', 'banks', 'app.elf')
        rom = bytearray(self.rom.read_bytes())
        damaged = rom.copy()
        damaged[struct.unpack_from('<I', rom, 0x20)[0] + 0x800] ^= 1
        (self.out/'bad.nds').write_bytes(damaged)
        self.reject('OVL100', 'verify-rom', '--elf', 'app.elf', '--out', 'banks', 'bad.nds')
        for field, code in [(0x20, 'OVL100'), (0x30, 'OVL180'), (0x48, 'OVL140')]:
            damaged = rom.copy()
            struct.pack_into('<I', damaged, field, 0)
            (self.out/'bad.nds').write_bytes(damaged)
            self.reject(code, 'verify-rom', '--out', 'banks', 'bad.nds')
        tool = self.temp/'corrupt'
        tool.write_text("""#!/bin/bash
set -e
ndstool "$@"
python3 - "$2" <<'PY'
from pathlib import Path
import struct, sys
p = Path(sys.argv[1])
r = bytearray(p.read_bytes())
fat, = struct.unpack_from('<I', r, 0x48)
start, = struct.unpack_from('<I', r, fat)
r[start] ^= 1
p.write_bytes(r)
PY
""")
        tool.chmod(0o755)
        self.publish('Overlay', 'OVL140', NDSTOOL=str(tool))

    def test_assets_and_small_slots(self):
        assets = self.temp/'assets'
        (assets/'sub').mkdir(parents=True)
        (assets/'aaa').write_bytes(b'first')
        (assets/'sub'/'asset').write_bytes(b'second')
        self.config.update(slots=1, restoreOnReturn=True, smallSlots=2, smallBytes=64)
        self.rules.write_text(json.dumps(self.config))
        self.publish('Overlay', NDS_NITROFS=str(assets), NDS_WINDOW_KB='864')
        self.assertIn(b'second', self.rom.read_bytes())
        (assets/'banks.bin').write_bytes(b'bad')
        self.publish('Overlay', 'OVL140', NDS_NITROFS=str(assets))


if __name__ == '__main__':
    OUT = Path(sys.argv.pop(1)).resolve()
    PACKAGES = Path(sys.argv.pop(1)).resolve()
    unittest.main()
