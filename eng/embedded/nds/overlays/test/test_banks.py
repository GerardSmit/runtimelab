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

    def test_no_io_closure(self):
        groups = {'a': {'outer': ['resident']}, 'b': {'inner': []}, 'c': {'other': ['outer']}}
        routes = {'resident': ['inner']}
        banks.conflicts(groups, ['a', 'b'], routes, ['a'])
        for locked, calls in [(['a'], routes), (['a', 'b'], {}), (['b'], routes)]:
            with self.assertRaisesRegex(ValueError, 'NDS160'):
                banks.conflicts(groups, locked, calls, ['a'])

    def test_direct_chain(self):
        groups = {'a': {'a': ['b']}, 'b': {'b': ['c']}, 'c': {'c': ['a']}}
        graph = banks.conflicts(groups)
        cfg = dict(slots=2, bytes=512)
        with self.assertRaisesRegex(ValueError, 'NDS121.*1536 B.*1024 B'):
            banks.check_slots(groups, graph, cfg)
        banks.check_slots(groups, graph, dict(cfg, restoreOnReturn=True))
        banks.check_slots(groups, graph, dict(cfg, slots=3))

    def test_bad_certificate(self):
        for colors in [None, {}, {'a': True}, {'a': 1}, {'a': 0, 'extra': 0}]:
            with self.assertRaisesRegex(ValueError, 'NDS170'):
                banks.verify({'a': set()}, colors, 1)

    def test_order_and_relocation(self):
        entries = [dict(name=n, size=8, bank=None, calls=[]) for n in 'abcd']
        self.assertEqual(banks.group(entries, 24, {'c': 20, 'a': 10}), {'@0': 24, '@1': 24})
        self.assertEqual(entries[0]['bank'], entries[2]['bank'])
        self.assertEqual(banks.fingerprint(b'abcd1234', [4]), banks.fingerprint(b'abcd4321', [4]))
        self.assertNotEqual(banks.fingerprint(b'abcd1234', [4]), banks.fingerprint(b'xbcd1234', [4]))

    def test_mixed_hot_group(self):
        entries = [dict(name=n, size=size, bank=None, calls=[])
                   for n, size in [('tiny', 8), ('wide', 28), ('cold', 8), ('other', 20)]]
        entries.append(dict(name='manual', size=8, bank='named', calls=[]))
        sizes = banks.group(entries, 16, {'tiny': 99, 'wide': 3, 'other': 1, 'manual': 4}, 44)
        self.assertEqual(sizes['@0'], 44)
        self.assertEqual([e['bank'] for e in entries], ['@0', '@0', '@2', '@1', 'named'])

    def test_profile_pages_keep_cold_filler_separate(self):
        entries = [dict(name=n, size=s, bank=None, calls=[]) for n,s in
                   [('hot', 32), ('p1', 12), ('p2', 8), ('wide', 44), ('cold', 4)]]
        sizes = banks.group(entries, 64, {'hot': 100, 'p1': 3, 'p2': 2, 'wide': 1},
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
            sizes = banks.group(entries, 64, {}, clusters={'a': 1, 'b': 1, 'c': 1, 'd': 2})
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
            for change in (dict(pagesPerSlot=9), dict(pageWeight=0), dict(smallSlots=1),
                           dict(pagesPerSlot=True), dict(smallSlots=64), dict(pageWeight=-1)):
                args.rules.write_text(json.dumps({**cfg, **change}))
                with self.assertRaisesRegex(ValueError, 'NDS110 invalid DS overlay page'):
                    banks.plan(args)

    def test_native_loader(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)/'cache'
            for mode, extra in ((0, []), (1, []), (1, ['-DSMALL_COUNT=2', '-DSMALL_BYTES=32']),
                                (1, ['-DTEST_PREFIX', '-DSMALL_COUNT=2', '-DSMALL_BYTES=32']),
                                (1, ['-DTEST_PREFIX', '-DSMALL_COUNT=2', '-DSMALL_BYTES=64',
                                     '-DPAGES_PER_SLOT=2', '-DNDS_WORD_CHECKSUM=1']),
                                (1, ['-DTEST_PREFIX', '-DSMALL_COUNT=2', '-DSMALL_BYTES=96',
                                     '-DPAGES_PER_SLOT=2', '-DNDS_WORD_CHECKSUM=1'])):
                subprocess.run(['cc', '-std=c11', '-O2', '-Wall', '-Wextra', '-Werror',
                                f'-DRESTORE_ON_RETURN={mode}', *extra, '-I', HERE, HERE/'cache.c',
                                '-o', path], check=True)
                subprocess.run([path], check=True)

    def test_resident_callback(self):
        graph = {'a': {'outer': ['resident']}, 'b': {'inner': []}, 'c': {'other': []}}
        calls = banks.Calls(closed=True)
        for entries in graph.values():
            for name, edges in entries.items():
                calls.add(name, edges)
        calls.add('resident', ['*'])
        calls.add('callback', ['inner'])
        calls.addresses.add('callback')
        selected = {'outer', 'inner', 'other'}
        routes, exposed = calls.summarize(selected)
        self.assertEqual(exposed, 1)
        self.assertEqual(banks.conflicts(graph, routes=routes)['a'], {'b'})
        calls.closed = False
        routes, _ = calls.summarize(selected)
        self.assertEqual(banks.conflicts(graph, routes=routes)['a'], {'b', 'c'})

    def test_restore_with_preload(self):
        graph = {'a': {'b', 'c'}, 'b': {'a', 'c'}, 'c': {'a', 'b'}}
        capacity = banks.capacity_graph(graph, dict(restoreOnReturn=True, preload=['a']))
        self.assertEqual(capacity, {'a': {'b', 'c'}, 'b': {'a'}, 'c': {'a'}})
        with self.assertRaisesRegex(ValueError, 'NDS122'):
            banks.color(capacity, dict.fromkeys(capacity, 1), 1)

    def test_trace(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            args = SimpleNamespace(out=path, image=path/'test.ram')
            report = dict(layout_id=42, config={}, sizes={'visitor': 64}, summary={'cache': 96},
                          entries=[dict(name='Visit', bank='visitor')],
                          trace=dict(nds_layout=0x2000000, nds_count=0x2000004, nds_dropped=0x2000008,
                                     nds_events=0x200000c, capacity=2))
            (path/'plan.json').write_text(json.dumps(report))
            ram = bytearray(4194304)
            struct.pack_into('<5I', ram, 0, 42, 2, 0, 0x80000000, 0x40000000)
            args.image.write_bytes(ram)
            banks.profile(args)
            self.assertEqual(json.loads((path/'profile.json').read_text())['weights'], {'Visit': 1})
            info = json.loads((path/'working-set.json').read_text())
            self.assertEqual(info, dict(working_set_bytes=64, distinct_banks=1,
                                        gate_misses=1, gate_load_bytes=64, cache_bytes=96))
            ram[8] = 1
            args.image.write_bytes(ram)
            with self.assertRaisesRegex(ValueError, 'truncated'):
                banks.profile(args)


if __name__ == '__main__':
    unittest.main()
