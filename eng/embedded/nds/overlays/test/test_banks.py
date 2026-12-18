# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

from pathlib import Path
import json
import struct
from types import SimpleNamespace
import subprocess
import sys
import tempfile
import unittest

HERE = Path(__file__).parent.resolve()
sys.path.insert(0, str(HERE.parent))
import banks


class TestPlanner(unittest.TestCase):
    def test_siblings(self):
        graph = banks.conflicts({'a': {'root': ['left', 'right']},
                                 'b': {'left': []}, 'c': {'right': []}})
        colors = banks.color(graph, dict.fromkeys(graph, 1), 2)
        banks.verify(graph, colors, 2)
        self.assertEqual(colors['b'], colors['c'])
        with self.assertRaisesRegex(ValueError, 'NDS122'):
            banks.color(graph, dict.fromkeys(graph, 1), 1)
        with self.assertRaisesRegex(ValueError, 'NDS170'):
            banks.verify(graph, dict.fromkeys(graph, 0), 2)

    def test_indirect_reentry_and_recursion(self):
        graph = banks.conflicts({'a': {'root': ['root', 'visit']},
                                 'b': {'visit': ['*']}, 'c': {'child': []}})
        self.assertEqual(graph['a'], {'b', 'c'})
        self.assertEqual(graph['b'], {'a', 'c'})
        self.assertEqual(graph['c'], {'a', 'b'})

    def test_lock(self):
        graph = banks.conflicts({'a': {'a': []}, 'b': {'b': []}, 'c': {'c': []}}, ['a'])
        self.assertEqual(graph['a'], {'b', 'c'})
        with self.assertRaisesRegex(ValueError, 'NDS160'):
            banks.conflicts({}, ['bad'])

    def test_order_and_relocation(self):
        entries = [dict(name=n, size=8, bank=None, calls=[]) for n in 'abcd']
        self.assertEqual(banks.group(entries, 16, {'c': 20, 'a': 10}), {'@0': 16, '@1': 16})
        self.assertEqual(entries[0]['bank'], entries[2]['bank'])
        self.assertEqual(banks.fingerprint(b'abcd1234', [4]), banks.fingerprint(b'abcd4321', [4]))
        self.assertNotEqual(banks.fingerprint(b'abcd1234', [4]), banks.fingerprint(b'xbcd1234', [4]))

    def test_native_loader(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)/'cache'
            subprocess.run(['cc', '-std=c11', '-O2', '-Wall', '-Wextra', '-Werror',
                            '-I', HERE, HERE/'cache.c', '-o', path], check=True)
            subprocess.run([path], check=True)

    def test_trace(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            args = SimpleNamespace(out=path, image=path/'test.ram')
            report = dict(layout_id=42, config={}, entries=[dict(name='Visit', bank='visitor')],
                          trace=dict(nds_layout=0x2000000, nds_count=0x2000004, nds_dropped=0x2000008,
                                     nds_events=0x200000c, capacity=2))
            (path/'plan.json').write_text(json.dumps(report))
            ram = bytearray(4194304)
            struct.pack_into('<5I', ram, 0, 42, 2, 0, 0x80000000, 0x40000000)
            args.image.write_bytes(ram)
            banks.profile(args)
            self.assertEqual(json.loads((path/'profile.json').read_text())['weights'], {'Visit': 1})
            ram[8] = 1
            args.image.write_bytes(ram)
            with self.assertRaisesRegex(ValueError, 'truncated'):
                banks.profile(args)


if __name__ == '__main__':
    unittest.main()
