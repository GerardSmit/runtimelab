# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

from pathlib import Path
import json
import shutil
import struct
from types import SimpleNamespace
import subprocess
import sys
import tempfile
import unittest

HERE = Path(__file__).parent.resolve()
sys.path.insert(0, str(HERE.parent))
import planner
from literals import pack_records

NDS = planner.load_backend('nds')


class TestPlanner(unittest.TestCase):
    def test_literal_order(self):
        # Profile misses and collisions may only affect placement. Distinct
        # records must keep their exact bytes and separate aligned addresses.
        strings = [('x', b'x\0\0\0', 2), ('y', b'y\0\0\0', 3), ('z', b'z\0\0\0', 3)]
        self.assertEqual(list(pack_records(strings, [])[1]), ['x', 'y', 'z'])
        records, targets = pack_records(strings, [99, 3])
        self.assertEqual(list(targets), ['y', 'z', 'x'])
        self.assertEqual(records[:4], b'STR1')
        for name, text, key in strings:
            at = targets[name]
            self.assertEqual(at % 4, 0)
            self.assertEqual(struct.unpack_from('<II', records, at), (1, key))
            self.assertEqual(records[at+8:at+12], text)

    def test_siblings(self):
        graph = planner.conflicts({'a': {'root': ['left', 'right']},
                                 'b': {'left': []}, 'c': {'right': []}})
        colors = planner.color(graph, dict.fromkeys(graph, 1), 2)
        planner.verify(graph, colors, 2)
        self.assertEqual(colors['b'], colors['c'])
        with self.assertRaisesRegex(ValueError, 'OVL122'):
            planner.color(graph, dict.fromkeys(graph, 1), 1)
        with self.assertRaisesRegex(ValueError, 'OVL170'):
            planner.verify(graph, dict.fromkeys(graph, 0), 2)

    def test_indirect_reentry_and_recursion(self):
        graph = planner.conflicts({'a': {'root': ['root', 'visit']},
                                 'b': {'visit': ['*']}, 'c': {'child': []}})
        self.assertEqual(graph['a'], {'b', 'c'})
        self.assertEqual(graph['b'], {'a', 'c'})
        self.assertEqual(graph['c'], {'a', 'b'})

    def test_lock(self):
        graph = planner.conflicts({'a': {'a': []}, 'b': {'b': []}, 'c': {'c': []}}, ['a'])
        self.assertEqual(graph['a'], {'b', 'c'})
        with self.assertRaisesRegex(ValueError, 'OVL160'):
            planner.conflicts({}, ['bad'])

    def test_no_io_closure(self):
        groups = {'a': {'outer': ['resident']}, 'b': {'inner': []}, 'c': {'other': ['outer']}}
        routes = {'resident': ['inner']}
        planner.conflicts(groups, ['a', 'b'], routes, ['a'])
        for locked, calls in [(['a'], routes), (['a', 'b'], {}), (['b'], routes)]:
            with self.assertRaisesRegex(ValueError, 'OVL160'):
                planner.conflicts(groups, locked, calls, ['a'])

    def test_direct_chain(self):
        groups = {'a': {'a': ['b']}, 'b': {'b': ['c']}, 'c': {'c': ['a']}}
        graph = planner.conflicts(groups)
        cfg = dict(slots=2, bytes=512)
        with self.assertRaisesRegex(ValueError, 'OVL121.*1536 B.*1024 B'):
            planner.check_slots(groups, graph, cfg)
        planner.check_slots(groups, graph, dict(cfg, restoreOnReturn=True))
        planner.check_slots(groups, graph, dict(cfg, slots=3))

    def test_bad_certificate(self):
        for colors in [None, {}, {'a': True}, {'a': 1}, {'a': 0, 'extra': 0}]:
            with self.assertRaisesRegex(ValueError, 'OVL170'):
                planner.verify({'a': set()}, colors, 1)

    def test_order_and_relocation(self):
        entries = [dict(name=n, size=8, bank=None, calls=[]) for n in 'abcd']
        self.assertEqual(planner.group(entries, 24, {'c': 20, 'a': 10}), {'@0': 24, '@1': 24})
        self.assertEqual(entries[0]['bank'], entries[2]['bank'])
        self.assertEqual(planner.fingerprint(b'abcd1234', [4]), planner.fingerprint(b'abcd4321', [4]))
        self.assertNotEqual(planner.fingerprint(b'abcd1234', [4]), planner.fingerprint(b'xbcd1234', [4]))

    def test_mixed_hot_group(self):
        entries = [dict(name=n, size=size, bank=None, calls=[])
                   for n, size in [('tiny', 8), ('wide', 28), ('cold', 8), ('other', 20)]]
        entries.append(dict(name='manual', size=8, bank='named', calls=[]))
        sizes = planner.group(entries, 16, {'tiny': 99, 'wide': 3, 'other': 1, 'manual': 4}, 44)
        self.assertEqual(sizes['@0'], 44)
        self.assertEqual([e['bank'] for e in entries], ['@0', '@0', '@2', '@1', 'named'])

    def test_profile_pages_keep_cold_filler_separate(self):
        entries = [dict(name=n, size=s, bank=None, calls=[]) for n,s in
                   [('hot', 32), ('p1', 12), ('p2', 8), ('wide', 44), ('cold', 4)]]
        sizes = planner.group(entries, 64, {'hot': 100, 'p1': 3, 'p2': 2, 'wide': 1},
                            page=32, threshold=3)
        hot, one, two, wide, cold = (e['bank'] for e in entries)
        self.assertEqual(one, two)
        self.assertEqual(sizes[one], 28)
        self.assertEqual(sizes[wide], 48)
        self.assertEqual(hot, cold)
        self.assertNotEqual(cold, one)

    def test_cluster_hints(self):
        def layout(order):
            entries = [dict(name=name, size=size, calls=[], bank=None) for name, size in order]
            sizes = planner.group(entries, 64, {}, clusters={'a': 1, 'b': 1, 'c': 1, 'd': 2})
            self.assertLessEqual(max(sizes.values()), 64)
            return {e['name']: e['bank'] for e in entries}
        methods = [('a', 36), ('b', 20), ('c', 12), ('d', 8), ('cold', 4)]
        ids = layout(methods)
        self.assertEqual(ids, layout(reversed(methods)))
        self.assertEqual(ids['a'], ids['b'])
        self.assertEqual(len(set(ids.values())), 4)

    def test_page_config(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            args = SimpleNamespace(out=path, rules=path/'rules.json', objects=[])
            cfg = dict(slots=1, bytes=512, depth=4, banks={}, reserve=2048,
                       smallSlots=2, smallBytes=256, restoreOnReturn=True, auto='.*',
                       pagesPerSlot=4, pageWeight=5)
            for invalid in ("45", [True], [-1], [1 << 32]):
                args.rules.write_text(json.dumps({**cfg, "literalOrder": invalid}))
                with self.assertRaisesRegex(ValueError, 'OVL110 invalid literal order'):
                    planner.plan(args, NDS)
            for change in (dict(pagesPerSlot=9), dict(pageWeight=0), dict(smallSlots=1),
                           dict(pagesPerSlot=True), dict(smallSlots=64), dict(pageWeight=-1)):
                args.rules.write_text(json.dumps({**cfg, **change}))
                with self.assertRaisesRegex(ValueError, 'OVL110 invalid overlay page'):
                    planner.plan(args, NDS)

    def test_console_defaults(self):
        # Rules can leave the cache geometry to the console backend.
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            args = SimpleNamespace(out=path, rules=path/'rules.json', objects=[], emit=False)
            args.rules.write_text(json.dumps(dict(auto='.*', banks={})))
            with self.assertRaisesRegex(ValueError, 'OVL130 no movable entries'):
                planner.plan(args, NDS)
            args.rules.write_text(json.dumps(dict(auto='.*', banks={}, slots=4, bytes=8192, depth=64,
                                                  reserve=NDS.MEMORY_LIMIT)))
            with self.assertRaisesRegex(ValueError, 'OVL110 invalid DS memory reservation'):
                planner.plan(args, NDS)
        with self.assertRaisesRegex(ValueError, 'OVL100'):
            planner.load_backend('none')

    def test_local_calls(self):
        # Two calls to the same neighbor, a call through a gate, and a
        # pointer to the neighbor. Only the two BL instructions are local.
        body = b'\xff\xf7\xfe\xff' * 3 + bytes(4)
        rel = b''.join(struct.pack('<II', offset, ref) for offset, ref in
                       [(0, 266), (4, 266), (8, 522), (12, 258)])
        elf = SimpleNamespace(
            data=lambda i: bytearray([body, rel][i]), rels={0: 1}, names=['.text.caller'],
            headers=[[0] * 5 + [16]], owners={0: [0, 3]},
            symbols=[('$t', 0, 0, 0, 0), ('other', 0, 0, 0x12, 2),
                     ('outside', 0, 0, 0x12, 3), ('$d', 12, 0, 0, 0)])
        normal, _, _ = NDS.relocate(elf, 0)
        for offset in (-48, 0, 80):
            code, refs, calls = NDS.relocate(elf, 0, True, {'other': offset})
            self.assertEqual(len(normal) - len(code), 12)
            self.assertEqual(calls, {'other', 'outside'})
            self.assertEqual(list(struct.iter_unpack('<II', refs)), [(24, 514), (12, 258)])
            for pos, destination in ((0, offset), (4, offset), (8, 16)):
                hi, lo = struct.unpack_from('<HH', code, pos)
                delta = ((hi & 2047) << 12) | ((lo & 2047) << 1)
                self.assertEqual(pos + 4 + ((delta ^ 0x400000) - 0x400000), destination)
        for bad in (1, -0x400000, 0x400004):
            with self.assertRaisesRegex(ValueError, 'OVL140'):
                NDS.relocate(elf, 0, True, {'other': bad})

    def test_profile_aliases(self):
        before = ('Type___Step_g__Draw_93_0', 'Type___c__DisplayClass93_0___Step_b__1',
                  'Type___Step_d__93__MoveNext', 'Type___c___Step_b__93_2')
        after = [name.replace('93', '105') for name in before]
        self.assertEqual(planner.profile_aliases(before, after), dict(zip(before, after)))
        # Preserve lambda ordinals and ordinary numeric suffixes. Never pick
        # an overload when the recorded or the current profile is ambiguous.
        self.assertFalse(planner.profile_aliases(before, before))
        self.assertFalse(planner.profile_aliases(before, [name.replace('_0', '_4').replace('_2', '_3')
                                                       for name in after if 'MoveNext' not in name]))
        self.assertFalse(planner.profile_aliases(['Type__Step_93_0'], ['Type__Step_105_0']))
        self.assertFalse(planner.profile_aliases([before[0]], [before[0], after[0]]))
        self.assertFalse(planner.profile_aliases([before[0], after[0]], ['Type___Step_g__Draw_99_0']))

    def test_prefetch_layout(self):
        names = {name: i for i, name in enumerate('abc')}
        entries = [dict(name=x, bank=x[0]) for x in ('a', 'a2', 'b', 'c', 'c2')]
        self.assertEqual(planner.prefetch_layout({
            'gone': ['a'], 'a': ['a2', 'c', 'gone', 'c2'], 'a2': ['b', 'c'], 'b': ['a']
        }, entries, names), ([(0, 0, 2), (1, 2, 3)], [2, 1, 0]))
        for hints in ([], {'a': 'b'}, {'a': [1]}, {'a': ['']}):
            with self.assertRaisesRegex(ValueError, 'OVL110'):
                planner.prefetch_layout(hints, entries, names)

    def test_native_loader(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)/('cache.exe' if sys.platform == 'win32' else 'cache')
            cc = shutil.which('cc') or shutil.which('clang') or 'cc'
            for mode, extra in ((0, []), (1, []), (1, ['-DSMALL_COUNT=2', '-DSMALL_BYTES=32']),
                                (1, ['-DTEST_PREFIX', '-DSMALL_COUNT=2', '-DSMALL_BYTES=32']),
                                (1, ['-DTEST_PREFIX', '-DSMALL_COUNT=2', '-DSMALL_BYTES=64',
                                     '-DPAGES_PER_SLOT=2', '-DOVERLAY_WORD_CHECKSUM=1']),
                                (1, ['-DTEST_PREFIX', '-DSMALL_COUNT=2', '-DSMALL_BYTES=96',
                                     '-DPAGES_PER_SLOT=2', '-DOVERLAY_WORD_CHECKSUM=1']),
                                (1, ['-DTEST_PREFIX', '-DSMALL_COUNT=3', '-DSMALL_BYTES=64',
                                     '-DPAGES_PER_SLOT=2', '-DOVERLAY_WORD_CHECKSUM=1']),
                                (1, ['-DTEST_PREFIX', '-DSMALL_COUNT=3', '-DSMALL_BYTES=96',
                                     '-DPAGES_PER_SLOT=2', '-DOVERLAY_WORD_CHECKSUM=1']),
                                (1, ['-DTEST_PREFETCH', '-DSMALL_COUNT=3', '-DSMALL_BYTES=96',
                                     '-DPAGES_PER_SLOT=2', '-DOVERLAY_WORD_CHECKSUM=1']),
                                (1, ['-DTEST_PREFETCH', '-DSMALL_COUNT=3', '-DSMALL_BYTES=64',
                                     '-DPAGES_PER_SLOT=2', '-DOVERLAY_WORD_CHECKSUM=1'])):
                subprocess.run([cc, '-std=c11', '-O2', '-Wall', '-Wextra', '-Werror',
                                f'-DRESTORE_ON_RETURN={mode}', *extra, '-I', HERE, HERE/'cache.c',
                                '-o', path], check=True)
                subprocess.run([path], check=True)

    def test_resident_callback(self):
        graph = {'a': {'outer': ['resident']}, 'b': {'inner': []}, 'c': {'other': []}}
        calls = planner.Calls(NDS, closed=True)
        for entries in graph.values():
            for name, edges in entries.items():
                calls.add(name, edges)
        calls.add('resident', ['*'])
        calls.add('callback', ['inner'])
        calls.addresses.add('callback')
        selected = {'outer', 'inner', 'other'}
        routes, exposed = calls.summarize(selected)
        self.assertEqual(exposed, 1)
        self.assertEqual(planner.conflicts(graph, routes=routes)['a'], {'b'})
        calls.closed = False
        routes, _ = calls.summarize(selected)
        self.assertEqual(planner.conflicts(graph, routes=routes)['a'], {'b', 'c'})

    def test_restore_with_preload(self):
        graph = {'a': {'b', 'c'}, 'b': {'a', 'c'}, 'c': {'a', 'b'}}
        capacity = planner.capacity_graph(graph, dict(restoreOnReturn=True, preload=['a']))
        self.assertEqual(capacity, {'a': {'b', 'c'}, 'b': {'a'}, 'c': {'a'}})
        with self.assertRaisesRegex(ValueError, 'OVL122'):
            planner.color(capacity, dict.fromkeys(capacity, 1), 1)

    def test_packaged_cartridge(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            image = path/'game.nds'
            args = SimpleNamespace(image=image, out=path, static=False, elf=None)
            image.touch()
            with self.assertRaisesRegex(ValueError, 'OVL100'):
                NDS.verify_rom(args)
            data = bytearray(0x600)
            struct.pack_into('<4I', data, 0x20, 0x200, 0x02004000, 0x02004000, 0x100)
            struct.pack_into('<4I', data, 0x30, 0x300, 0x02380000, 0x02380000, 0x100)
            struct.pack_into('<4I', data, 0x40, 0x400, 19, 0x420, 8)
            struct.pack_into('<IHH', data, 0x400, 8, 0, 1)
            data[0x408:0x413] = b'\x09banks.bin\0'
            struct.pack_into('<II', data, 0x420, 0x500, 0x504)
            data[0x500:0x504] = b'bank'
            (path/'rom').mkdir()
            (path/'rom'/'banks.bin').write_bytes(b'bank')
            image.write_bytes(data)
            NDS.verify_rom(args)
            for address in (0x501, 0x424):
                broken = bytearray(data)
                broken[address] ^= 1
                image.write_bytes(broken)
                with self.assertRaisesRegex(ValueError, 'OVL140'):
                    NDS.verify_rom(args)

    def test_trace(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            args = SimpleNamespace(out=path, image=path/'test.ram')
            report = dict(layout_id=42, config={}, sizes={'visitor': 64}, summary={'cache': 96},
                          entries=[dict(name='Visit', bank='visitor')],
                          trace=dict(overlay_layout=0x2000000, overlay_count=0x2000004, overlay_dropped=0x2000008,
                                     overlay_events=0x200000c, capacity=2))
            (path/'plan.json').write_text(json.dumps(report))
            ram = bytearray(4194304)
            struct.pack_into('<5I', ram, 0, 42, 2, 0, 0x80000000, 0x40000000)
            args.image.write_bytes(ram)
            planner.profile(args, NDS)
            self.assertEqual(json.loads((path/'profile.json').read_text())['weights'], {'Visit': 1})
            info = json.loads((path/'working-set.json').read_text())
            self.assertEqual(info, dict(working_set_bytes=64, distinct_banks=1,
                                        gate_misses=1, gate_load_bytes=64, cache_bytes=96))
            ram[8] = 1
            args.image.write_bytes(ram)
            with self.assertRaisesRegex(ValueError, 'truncated'):
                planner.profile(args, NDS)


if __name__ == '__main__':
    unittest.main()
