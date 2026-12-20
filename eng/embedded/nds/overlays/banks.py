#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Plan and package position-independent ARMv5TE Thumb banks from ILC objects."""

import argparse
from collections import defaultdict
import hashlib
import json
import mmap
from pathlib import Path
import re
import struct
import sys


def require(condition, message):
    if not condition:
        raise ValueError(message)


def string(data, index):
    return data[index:data.index(0, index)].decode()


class Elf:
    """Little-endian ARM ELF32, normal section numbering, a single symbol table."""

    def __init__(self, path, kind):
        self.path = path
        self.raw = bytearray(path.read_bytes())
        require(self.raw[:6] == b'\x7fELF\x01\x01' and self.read('HH', 16) == (kind, 40),
                f'NDS130 expected ARM ELF32 {path}')
        self.start, = self.read('I', 32)
        size, count, self.strings = self.read('HHH', 46)
        require(size == 40 and count > 0, 'Unsupported ELF sections')
        self.headers = [list(self.read('10I', self.start + 40*i)) for i in range(count)]
        names = self.data(self.strings)
        self.names = [string(names, h[0]) for h in self.headers]
        sym, = [h for h in self.headers if h[1] == 2]
        self.sym_start = sym[4]
        strings = self.data(sym[6])
        self.symbols = []
        self.owners = defaultdict(list)
        for pos in range(sym[4], sym[4]+sym[5], 16):
            name, value, length, info, _, section = self.read('IIIBBH', pos)
            self.owners[section].append(len(self.symbols))
            self.symbols.append((string(strings, name), value, length, info, section))
        self.rels = {}
        self.blocked = set()
        for i, h in enumerate(self.headers):
            if h[1] not in (4, 9):
                continue
            require(h[1] == 9 and h[7] not in self.rels, 'Unsupported relocation table')
            self.rels[h[7]] = i
            for _, r in struct.iter_unpack('<II', self.data(i)):
                _, _, _, info, dest = self.symbols[r >> 8]
                # Local section references can bypass a permanent entry point.
                if info >> 4 == 0 and h[7] != dest and self.headers[h[7]][1] != 0x70000001:
                    self.blocked.add(dest)

    def read(self, fmt, offset):
        return struct.unpack_from('<'+fmt, self.raw, offset)

    def data(self, i):
        h = self.headers[i]
        return self.raw[h[4]:h[4]+h[5]]

    def address(self, addr, size):
        h, = [h for h in self.headers if h[1] == 1 and h[3] <= addr and addr+size <= h[3]+h[5]]
        return h[4] + addr - h[3]

    def replace(self, i, data):
        self.raw.extend(bytes(-len(self.raw) % 4))
        self.headers[i][4:6] = len(self.raw), len(data)
        self.raw.extend(data)

    def redirect(self, out, changes):
        names = self.data(self.strings)
        for index, (entry, symbol, body, relocations) in changes.items():
            # The original global becomes undefined. Address-taken methods
            # and calls from outside this bank bind to the resident gate.
            struct.pack_into('<IIBBH', self.raw, self.sym_start+16*symbol+4, 0, 0, 0x12, 0, 0)
            self.headers[index][0] = len(names)
            names.extend(f'.bank{entry}\0'.encode())
            self.replace(index, body)
            if index in self.rels:
                self.replace(self.rels[index], relocations)
        self.replace(self.strings, names)
        for i, h in enumerate(self.headers):
            struct.pack_into('<10I', self.raw, self.start+40*i, *h)
        out.write_bytes(self.raw)


# Only helpers known to have no managed callbacks. Other targets are
# conservatively assumed capable of reaching every exported gate.
HELPER = re.compile(r'__aeabi_(read_tp|[fd](cmp(eq|lt|gt|le|ge|un)|add|sub|mul|div)|'
                    r'[iu]2[fd]|mem(clr|set|cpy|move)(4|8)?)|'
                    r'__atomic_(load|store)_4|__sync_synchronize|RhpFailFastForStackOverflow|'
                    r'Rhp(GcPoll|WaitForGC2)')


def relocate(elf, i, restore=False, local=None):
    """Resolve Thumb calls to the same bank directly, and all others via veneers."""
    body = elf.data(i)
    body.extend(bytes(-len(body) % 4))
    relocations = bytearray()
    targets = {}
    calls = set()
    patched = set()
    for pos, ref in struct.iter_unpack('<II', elf.data(elf.rels[i]) if i in elf.rels else b''):
        name, _, _, info, section = elf.symbols[ref >> 8]
        kind = ref & 255
        # A materialized address of the body would bypass the gate after
        # an eviction. Only relative calls can use a bank-local address.
        require(pos + 4 <= elf.headers[i][5] and (section != i or kind == 10) and kind in (2, 10, 108),
                f'NDS130 unsafe relocation {kind} in {elf.names[i]}')
        if kind != 10:
            relocations.extend(struct.pack('<II', pos, ref))
            continue
        require(body[pos:pos+4] == b'\xff\xf7\xfe\xff' and info >> 4 and name,
                f'NDS130 unsupported Thumb call to {name}')
        if not HELPER.fullmatch(name):
            calls.add(name)
        if local is not None and name in local:
            # The caller pins the entire bank, including the target. A
            # suspended bank is restored at the same address before return.
            delta = local[name] - pos - 4
            require(delta % 2 == 0 and -(1 << 22) <= delta < (1 << 22),
                    'NDS140 local call out of range')
            struct.pack_into('<HH', body, pos, 0xf000 | ((delta >> 12) & 2047), 0xf800 | ((delta >> 1) & 2047))
            patched.add(pos)
            continue
        if name not in targets:
            targets[name] = len(body)
            # bx pc / nop / ldr pc,[pc,#-4] / .word target
            # ARMv5 interworking without clobbering an argument register.
            relocations.extend(struct.pack('<II', len(body)+8, (ref & ~255) | 2))
            body.extend(struct.pack('<HHII', 0x4778, 0x46c0, 0xe51ff004, 0))
        delta = targets[name] - pos - 4
        patched.add(pos)
        require(0 <= delta < 1 << 22, 'NDS140 veneer out of range')
        struct.pack_into('<HH', body, pos, 0xf000 | (delta >> 12), 0xf800 | ((delta >> 1) & 2047))

    # Scan only instruction ranges (LLVM marks literal pools with $d).
    marks = sorted((elf.symbols[j][1], elf.symbols[j][0][:2]) for j in elf.owners[i]
                   if elf.symbols[j][0].startswith('$'))
    require(marks and marks[0] == (0, '$t'), 'NDS130 expected Thumb mapping symbols')
    marks.append((elf.headers[i][5], ''))
    local_calls = set()
    starts = set()
    for (pos, mode), (end, _) in zip(marks, marks[1:]):
        if mode == '$d':
            continue
        require(mode == '$t', 'NDS130 mixed ARM/Thumb body')
        while pos < end:
            starts.add(pos)
            op, = struct.unpack_from('<H', body, pos)
            if restore:
                # Literal loads copy values. ADR or a high-register operation
                # reading PC can expose an address into the suspended body.
                reads_pc = (op & 0xf800 == 0xa000 or
                            (op & 0xfc00 == 0x4400 and (op >> 3) & 15 == 15))
                require(not reads_pc, f'NDS130 code address materialized by {elf.names[i]}')
            if op & 0xf800 == 0xf000:
                require(pos+4 <= end and body[pos+3] >= 0xf8, 'NDS130 unsupported BLX')
                if pos not in patched:
                    # LLVM also emits Thumb BL for long branches within a
                    # large function. The displacement is position independent.
                    low, = struct.unpack_from('<H', body, pos+2)
                    delta = ((op & 2047) << 12) | ((low & 2047) << 1)
                    if delta & 0x400000:
                        delta -= 0x800000
                    local_calls.add(pos + 4 + delta)
                pos += 4
                continue
            # BLX calls dispatch to addressable entries. Computed jumps
            # can also be tail branches or switch tables. Keep those opaque.
            if (op & 0xff00 == 0x4700 and op != 0x4770) or op & 0xff87 in (0x4487, 0x4687):
                calls.add('*' if op & 0xff87 == 0x4780 else '?')
            pos += 2
    require(local_calls <= starts and patched <= starts, 'NDS130 call outside Thumb instructions')
    return body, relocations, calls


def fingerprint(body, offsets):
    normalized = bytearray(body)
    for pos in offsets:
        require(0 <= pos <= len(body)-4 and pos % 4 == 0, 'NDS140 malformed literal relocation')
        normalized[pos:pos+4] = bytes(4)
    return hashlib.sha256(normalized).hexdigest()


class Calls:
    """Summarize resident code as well as payloads. Unknown native edges stay open."""

    def __init__(self, closed=False):
        self.closed = closed
        self.edges = {}
        self.addresses = set()
        self.extra = defaultdict(set)
        self.indirect = 0

    def scan(self, elf):
        # Record address use across partitions before deciding which methods
        # can be indirect targets. Include aliases and section+addend references.
        for src, ri in elf.rels.items():
            if elf.headers[src][1] == 0x70000001:  # unwind index, not a callable pointer
                continue
            for _, ref in struct.iter_unpack('<II', elf.data(ri)):
                name, _, _, _, dest = elf.symbols[ref >> 8]
                if ref & 255 in (10, 28, 29, 30):
                    if elf.names[src].startswith('.text.'):
                        origin = elf.names[src][6:]
                        if dest and dest < len(elf.names) and elf.names[dest].startswith('.text.'):
                            self.extra[origin].add(elf.names[dest][6:])
                        elif not HELPER.fullmatch(name):
                            self.extra[origin].add(name)
                    continue
                self.addresses.add(name)
                if dest and dest < len(elf.names) and elf.names[dest].startswith('.text.'):
                    self.addresses.add(elf.names[dest][6:])
        for j, (name, _, _, info, dest) in enumerate(elf.symbols):
            if dest and info >> 4 and elf.raw[elf.sym_start + 16*j + 13] & 3 != 2:
                self.addresses.add(name)
                if dest < len(elf.names) and elf.names[dest].startswith('.text.'):
                    self.addresses.add(elf.names[dest][6:])

    def add(self, name, edges):
        if name in self.edges:
            self.edges[name].add('?')
        else:
            self.edges[name] = set(edges)
        if '*' in edges:
            self.indirect += 1

    def summarize(self, selected):
        # With an audited host, entry from native code must also go through
        # an exported or address-taken root. Without that contract an opaque
        # call invalidates the bound, even through a chain of resident calls.
        exposed = self.addresses.intersection(self.edges)
        roots = {target for name in selected for target in self.edges[name]} - selected
        roots.add('*')
        summaries = {}
        for root in sorted(roots):
            pending = [root]
            seen = set()
            reached = set()
            while pending:
                node = pending.pop()
                if node in seen:
                    continue
                seen.add(node)
                if node in selected:
                    reached.add(node)
                elif node == '*':
                    if not self.closed:
                        reached.add('?')
                    elif root == '*':
                        pending.extend(exposed)
                    else:
                        reached.add('*')
                elif node in self.edges:
                    pending.extend(self.edges[node])
                    pending.extend(self.extra[node])
                else:
                    reached.add('*' if self.closed else '?')
                if '?' in reached:
                    reached = {'?'}
                    break
            if root == '*':
                reached.discard('*')
            summaries[root] = sorted(reached)
        return summaries, len(exposed)


def capacity_graph(graph, config):
    if not config.get('restoreOnReturn'):
        return graph
    # All activations are synchronous. If no idle slot remains, exactly
    # one unlocked slot can be reused with a LIFO restoration obligation.
    locked = set(config.get('preload', []))
    return {b: (set(graph) - {b} if b in locked else set(locked)) for b in graph}


def conflicts(banks, preload=(), routes=None, no_io=()):
    graph = {b: set() for b in banks}
    for root in no_io:
        require(root in banks and root in preload, f'NDS160 noIo root {root} must be preloaded')
    owner = {name: b for b, members in banks.items() for name in members}
    for b, members in banks.items():
        pending = list(members)
        seen = set()
        while pending:
            name = pending.pop()
            if name in seen:
                continue
            seen.add(name)
            if name not in owner:
                if routes is not None and name in routes and (name != '?' or routes[name] != ['?']):
                    pending.extend(routes[name])
                    continue
                seen.update(owner)
                break
            pending.extend(banks[owner[name]][name])
        reached = {owner[n] for n in seen if n in owner}
        if b in no_io:
            missing = sorted(reached.difference(preload))
            require(not missing, f'NDS160 noIo root {b} can reach unlocked banks {missing}')
        for c in reached - {b}:
            graph[b].add(c)
            graph[c].add(b)
    for b in preload:
        require(b in banks, f'NDS160 unknown preloaded bank {b}')
        for c in banks.keys() - {b}:
            graph[b].add(c)
            graph[c].add(b)
    return graph


def color(graph, sizes, capacity):
    colors = {}
    for bank in sorted(graph, key=lambda b: (-len(graph[b]), -sizes[b], b)):
        used = {colors[c] for c in graph[bank] if c in colors}
        slot = next((s for s in range(capacity) if s not in used), None)
        require(slot is not None, f'NDS122 no assignment for {bank} with {capacity} slots, '
                f'{len(graph[bank])} conflicts including {sorted(graph[bank])[:6]}. See plan.json')
        colors[bank] = slot
    return colors


def check_slots(banks, graph, cfg):
    slots = cfg['slots']
    locked = set(cfg.get('preload', []))
    minimum = len(locked) + int(bool(banks.keys() - locked))
    require(minimum <= slots, f"NDS121 locked banks and working space require {minimum * cfg['bytes']} B, "
            f"budget {slots * cfg['bytes']} B")
    if cfg.get('restoreOnReturn') or len(banks) <= slots:
        return
    if slots == len(locked) + 1:
        for bank in sorted(banks.keys() - locked):
            targets = graph[bank] - locked
            require(not targets, f'NDS120 {bank} and {sorted(targets)[:1]} may overlap in the only unlocked slot')
        return
    # Look for a concrete chain of direct calls. Limit this diagnostic search.
    # The capacity certificate still covers every conservative edge.
    owner = {name: b for b in banks for name in banks[b]}
    pending = [(name, ()) for name in owner]
    for _ in range(4 * len(owner)):
        if not pending:
            break
        name, path = pending.pop()
        bank = owner[name]
        if bank in path:
            continue
        path += (bank,)
        count = len(locked.union(path))
        require(count <= slots, f"NDS121 direct chain {path} plus locked banks needs {count * cfg['bytes']} B, "
                f"budget {slots * cfg['bytes']} B")
        pending.extend((target, path) for target in banks[bank][name] if target in owner)


def verify(graph, colors, n):
    require(isinstance(colors, dict) and colors.keys() == graph.keys() and
            all(type(slot) is int for slot in colors.values()), 'NDS170 incomplete capacity certificate')
    for bank, edges in graph.items():
        require(0 <= colors[bank] < n and all(colors[bank] != colors[b] for b in edges),
                f'NDS170 invalid capacity certificate for {bank}')


def profile_aliases(recorded, current):
    """Match unambiguous Roslyn-generated helpers across builds for layout hints only."""
    def groups(names):
        result = defaultdict(set)
        for name in names:
            # Keep the containing type, method, overload, local function and
            # lambda ordinal. The method ordinal can change after any edit to
            # an earlier member of the type.
            key = re.sub(r'(__DisplayClass|_[bd]__)\d+(?=_)', r'\1#', name)
            key = re.sub(r'(_g__\w+?)_\d+_(\d+)(?=__|$|<)', r'\1_#_\2', key)
            if key != name:
                result[key].add(name)
        return result

    old, new = groups(recorded), groups(current)
    aliases = {}
    for key in old.keys() & new.keys():
        if len(old[key]) == len(new[key]) == 1:
            before, after = next(iter(old[key])), next(iter(new[key]))
            if before != after:
                aliases[before] = after
    return aliases


def validate_prefetch(hints):
    require(isinstance(hints, dict) and all(
        isinstance(key, str) and key and isinstance(names, list) and
        all(isinstance(name, str) and name for name in names) for key, names in hints.items()),
        'NDS110 prefetch must map method names to lists of method names')


def prefetch_layout(hints, entries, bank_ids):
    """Collapse profile hints to bank ids, preserving priority and ignoring stale symbols."""
    validate_prefetch(hints)
    owners = {e['name']: bank_ids[e['bank']] for e in entries}
    groups = {}
    for key, names in hints.items():
        anchor = owners.get(key)
        if anchor is None:
            continue
        targets = groups.setdefault(anchor, {})
        for name in names:
            target = owners.get(name)
            if target is not None and target != anchor:
                targets[target] = None
    rules, targets = [], []
    for anchor, group in sorted(groups.items()):
        if group:
            rules.append((anchor, len(targets), len(targets) + len(group)))
            targets.extend(group)
    require(not rules or (len(bank_ids) <= 65535 and len(targets) <= 65535),
            'NDS110 prefetch table exceeds 16-bit indices')
    return rules, targets


def group(entries, limit, weights, hot_limit=0, page=0, threshold=0, clusters=None):
    """Pack optional candidates together, keeping frequently visited methods adjacent."""
    automatic = [e for e in entries if e['bank'] is None]
    sizes = {}
    owners = {}
    if hot_limit:
        # A rare oversized method dictates the large slot size. Use its spare
        # space for the frequent callees of the measured workload. Prioritize
        # methods that cannot run in small slots, then fill the remaining gap.
        hot = [e for e in automatic if weights.get(e['name'], 0)]
        hot.sort(key=lambda e: (e['size'] + 4 <= limit, -weights[e['name']], -e['size'], e['name']))
        used = 0
        for e in hot:
            if used + e['size'] + 4 <= hot_limit:
                used += e['size'] + 4
                owners[e['name']] = e['bank'] = '@0'
        if used:
            sizes['@0'] = used
            automatic = [e for e in automatic if e['bank'] is None]
    # Cluster hints describe methods executed together in a recorded phase.
    # Split growing clusters at the slot limit. Keep the spare space private
    # so unrelated cold calls cannot evict other phases by accident.
    if clusters:
        groups = {}
        for e in automatic:
            label = clusters.get(e['name'])
            if label and e['size'] + 4 <= limit:
                groups.setdefault(label, []).append(e)
        for label in sorted(groups):
            bank = None
            for e in sorted(groups[label], key=lambda x: (-x['size'], x['name'])):
                if bank is None or sizes[bank] + e['size'] + 4 > limit:
                    bank = f'@{len(sizes)}'
                    sizes[bank] = 0
                e['bank'] = bank
                sizes[bank] += e['size'] + 4
        automatic = [e for e in automatic if e['bank'] is None]
    private = set(sizes) if clusters else set()
    pages = {}
    for e in sorted(automatic, key=lambda e: (-weights.get(e['name'], 0), -e['size'], e['name'])):
        # Give less frequent profiled methods a smaller transfer unit. Keep
        # unprofiled filler out of these banks even when space remains.
        weight = weights.get(e['name'], 0)
        compact = page and 0 < weight <= threshold
        capacity = page if compact else limit
        related = {owners[c] for c in e['calls'] if c in owners}
        choices = [b for b in (pages if compact else sizes)
                   if b not in private and sizes[b] + e['size'] + 4 <= capacity and (compact or b not in pages)]
        if choices:
            bank = max(choices, key=lambda b: (b in related, sizes[b]))
        else:
            bank = f'@{len(sizes)}'
            sizes[bank] = 0
            if compact:
                pages[bank] = None
        sizes[bank] += e['size'] + 4
        owners[e['name']] = e['bank'] = bank
    return sizes


def plan(args):
    config = json.loads(args.rules.read_text())
    optional = {'auto', 'weights', 'preload', 'noIo', 'closedCalls', 'restoreOnReturn', 'smallSlots', 'smallBytes', 'packHot'}
    optional.update({'pagesPerSlot', 'pageWeight', 'clusters', 'prefetch', 'literalOrder'})
    require(set(config) - optional == {'slots', 'bytes', 'depth', 'banks', 'reserve'},
            'Expected slots, bytes per slot, depth, reserve and banks')
    slots, limit, depth, reserve = (config[k] for k in ('slots', 'bytes', 'depth', 'reserve'))
    require(all(type(x) is int and x > 0 for x in (slots, limit, depth, reserve)) and
            limit % 32 == 0 and slots <= 255 and depth <= 65535 and
            slots*limit + reserve < 0x380000, 'NDS110 invalid DS memory reservation')
    rules = config['banks']
    flow = Calls(config.get('closedCalls', False))
    restore = config.get('restoreOnReturn', False)
    small, unit = config.get('smallSlots', 0), config.get('smallBytes', 0)
    require(type(small) is int and type(unit) is int and
            ((small == unit == 0) or (0 < small <= 255-slots and 0 < unit < limit and unit % 32 == 0 and
                                      restore and not config.get('preload'))) and
            small*unit + slots*limit + reserve < 0x380000,
            'NDS110 small slots require aligned sizes, restoration, no preloads and sufficient space')
    require(type(restore) is bool, 'Expected boolean restoreOnReturn')
    require(type(config.get('closedCalls', False)) is bool, 'Expected boolean closedCalls')
    auto = config.get('auto')
    literal_order = config.get('literalOrder', [])
    require(isinstance(literal_order, list) and all(type(v) is int and 0 <= v < 1 << 32 for v in literal_order),
            'NDS110 invalid DS literal order')
    weights = config.get('weights', {})
    clusters = config.get('clusters', {})
    require(isinstance(clusters, dict) and all(type(x) is int and x > 0 for x in clusters.values()),
            'NDS110 clusters must map method names to positive integers')
    pack_hot = config.get('packHot', False)
    pages = config.get('pagesPerSlot', 1)
    threshold = config.get('pageWeight', 0)
    require(type(pages) is int and type(threshold) is int and
            ((pages == 1 and threshold == 0) or
             (2 <= pages <= 16 and threshold > 0 and small >= 2 and
              unit >= 32*pages and slots + small*pages <= 255)),
            'NDS110 invalid DS overlay page configuration')
    require(type(pack_hot) is bool and (not pack_hot or small), 'NDS110 packHot requires mixed-size slots')
    preload = config.get('preload', [])
    for key in ('preload', 'noIo'):
        names = config.get(key, [])
        require(isinstance(names, list) and all(isinstance(b, str) and b in rules for b in names),
                f'NDS160 {key} requires named banks')
    require(isinstance(rules, dict) and (rules or auto) and
            all(b and not b.startswith('@') and isinstance(v, list) and v for b, v in rules.items()),
            'Empty or reserved bank name')
    require(isinstance(weights, dict) and all(type(w) is int and w >= 0 for w in weights.values()),
            'Expected nonnegative integer method weights')
    resident = {}
    entries = []
    matches = set()
    objects = []
    has_tokens = False
    pending = []
    args.out.mkdir(exist_ok=True, parents=True)
    for path in args.objects:
        require(path.name not in objects, f'Duplicate object {path}')
        require(not args.emit or path.resolve() != (args.out/path.name).resolve(),
                'Do not overwrite original compiler output')
        objects.append(path.name)
        elf = Elf(path, 1)
        has_tokens |= any(n.startswith('__Rom_') for n, *_ in elf.symbols)
        flow.scan(elf)
        changes = {}
        for i, section in enumerate(elf.names):
            if not section.startswith('.text.'):
                continue
            name = section[6:]
            selected = [(b, p) for b in rules for p in rules[b] if re.fullmatch(p, name)]
            candidate = selected or (auto and re.fullmatch(auto, name))
            require(len(selected) <= 1, f'NDS130 ambiguous entry {name}')
            bank = selected[0][0] if selected else None
            matches.update(selected)
            ids = [j for j in elf.owners[i] if elf.symbols[j][3] >> 4]
            h = elf.headers[i]
            try:
                body, relocations, calls = relocate(elf, i, restore and bool(candidate))
            except ValueError as error:
                flow.add(name, {'?'})
                if selected:
                    raise
                if candidate:
                    resident[name] = str(error)
                continue
            flow.add(name, calls)
            if not candidate:
                continue
            try:
                require(re.fullmatch(r'[\w.<>]+', name, re.ASCII) and i not in elf.blocked and
                        len(ids) == 1 and h[2] == 6 and h[8] <= 4 and
                        elf.symbols[ids[0]][:2] == (name, 1) and elf.symbols[ids[0]][3] == 0x12,
                        f'NDS130 {name} has aliases, escaped local addresses or unsupported ABI')
                literals = [pos for pos, ref in struct.iter_unpack('<II', relocations)]
                signature = fingerprint(body, literals)
                require(len(body)+4 <= limit, f'NDS140 {name} needs {len(body)+4} bytes, slot {limit}')
            except ValueError as error:
                if selected:
                    raise
                resident[name] = str(error)
                continue
            changes[i] = len(entries), ids[0], body, relocations
            entries.append(dict(name=name, bank=bank, size=len(body), literals=literals, signature=signature,
                                calls=sorted(calls), original=h[5]))
        pending.append((elf, changes))
    missing = [(b, p) for b in rules for p in rules[b] if (b, p) not in matches]
    require(not missing, f'NDS130 unmatched rules {missing}')
    require(entries and len({e['name'] for e in entries}) == len(entries),
            'NDS130 no movable entries or duplicate gate')
    # Profile hints cannot alter explicit selection, residency or no-I/O rules.
    prefetch = config.get('prefetch', {})
    validate_prefetch(prefetch)
    if weights or clusters or prefetch:
        recorded = set(weights) | set(clusters) | set(prefetch)
        for targets in prefetch.values():
            recorded.update(targets)
        aliases = profile_aliases(recorded, (e['name'] for e in entries))
        weights = {aliases.get(k, k): v for k, v in weights.items()}
        clusters = {aliases.get(k, k): v for k, v in clusters.items()}
        prefetch = {aliases.get(k, k): [aliases.get(v, v) for v in group_names]
                    for k, group_names in prefetch.items()}
    banks = {b: {} for b in rules}
    banks.update({b: {} for b in group(entries, unit or limit, weights, limit if pack_hot else 0,
                                       (unit//pages & ~31) if pages > 1 else 0, threshold, clusters)})
    bank_ids = {b: i for i, b in enumerate(banks)}
    hints, targets = prefetch_layout(prefetch, entries, bank_ids)
    require(not hints or pages > 1, 'NDS110 prefetch requires a paged cache')
    for i, e in enumerate(entries):
        e['section'] = i
    by_name = {e['name']: e for e in entries}
    direct = {}
    sizes = dict.fromkeys(banks, 0)
    for e in entries:
        b = e['bank']
        # Group conservatively with all veneers present. Removing local
        # veneers afterwards cannot make the bank exceed its capacity.
        neighbors = [t for t in e['calls'] if t in by_name and by_name[t]['bank'] == b]
        if neighbors:
            direct[e['section']] = neighbors
            e['size'] -= 12 * len(neighbors)
        e['offset'] = sizes[b]
        sizes[b] += e['size']
        banks[b][e['name']] = e['calls']
    for elf, changes in pending:
        for i, (entry, symbol, _, _) in changes.items():
            if entry not in direct:
                continue
            e = entries[entry]
            local = {target: by_name[target]['offset'] - e['offset'] for target in direct[entry]}
            body, relocations, _ = relocate(elf, i, restore, local)
            require(len(body) == e['size'], 'NDS140 inconsistent local call layout')
            e['literals'] = [pos for pos, ref in struct.iter_unpack('<II', relocations)]
            e['signature'] = fingerprint(body, e['literals'])
            changes[i] = entry, symbol, body, relocations
        if args.emit:
            elf.redirect(args.out/elf.path.name, changes)
    pending.clear()
    entries.sort(key=lambda e: bank_ids[e['bank']])
    for b in banks:
        sizes[b] += 4 * len(banks[b])
    routes, exposed = flow.summarize({e['name'] for e in entries})
    graph = conflicts(banks, preload, routes, config.get('noIo', []))
    report = dict(config=config, wordChecksum=True, order=list(banks), sizes=sizes, objects=objects, entries=entries, resident=resident,
                  routes=routes, conflicts={b: sorted(c) for b, c in graph.items()})
    report['summary'] = dict(input_text=sum(e['original'] for e in entries), local_targets=sum(map(len, direct.values())),
                             methods=len(flow.edges), addressable=exposed, indirect_callers=flow.indirect,
                             resolved_routes=sum('?' not in targets for targets in routes.values()),
                             packed_text=sum(sizes.values()), cache=slots*limit+small*unit,
                             gates=4*len(entries)+8*((len(entries)+509)//510), directory=12*len(banks),
                             entry_table=4*(len(banks)+1))
    print(f"{len(entries)} gates, {len(banks)} banks, {slots*limit+small*unit} bytes cache, "
          f"{len(resident)} excluded candidates")
    output = args.out/'plan.json'
    output.write_text(json.dumps(report, indent=2))
    for bank, size in sizes.items():
        require(size <= limit, f'NDS140 bank {bank} requires {size} bytes, capacity {limit}')
    capacity = capacity_graph(graph, config)
    try:
        colors = color(capacity, sizes, slots)
    except ValueError:
        check_slots(banks, graph, config)
        raise
    verify(capacity, colors, slots)
    report['colors'] = colors
    assignments = ''
    require(not (has_tokens and config.get('noIo')), 'NDS160 noIo cannot guarantee lazy literal availability')
    if args.emit and has_tokens:
        from literals import split_literals
        info, assignments = split_literals([args.out/name for name in objects], args.out, Elf, require, literal_order)
        if info:
            info['sha256'] = hashlib.sha256((args.out/'literals.bin').read_bytes()).hexdigest()
            report['literals'] = info
            print(f"{info['count']} ROM literals, {info['saved']} B removed from frozen data")
    report['layout_id'] = int(hashlib.sha256(json.dumps(report, sort_keys=True).encode()).hexdigest()[:8], 16)
    output.write_text(json.dumps(report, indent=2))
    if not args.emit:
        return

    # ld resolves resident addresses, including TLS offsets. No payload is
    # mapped into a PT_LOAD. The ELF retains the section for inspection.
    script = args.script.read_text()
    require('LENGTH = 0x27c000' in script, 'Unexpected Calico linker script')
    script = script.replace('LENGTH = 0x27c000', 'LENGTH = 0x2bc000')
    end = script.rindex('}')
    payloads = '\n'.join(f'KEEP(*(.bank{e["section"]}))' for e in entries)
    script = script[:end] + f'''
    ASSERT(__heap_start_ntr + {reserve} <= 0x02380000, "NDS110 insufficient runtime reserve")
    .ovpayload 0x08000000 : {{ {payloads} }} :NONE
}}
'''
    (args.out/'bank.ld').write_text(script + '\n' + assignments + '\n')
    gates = ['.syntax unified', '.thumb', '.section .text.nds_gates,"ax"', '.balign 4',
             '.global nds_entries', 'nds_entries:']
    for i, e in enumerate(entries):
        name = '"' + e['name'] + '"'
        gates.extend([f'.global {name}', f'.type {name}, %function', '.thumb_func', f'{name}:',
                      'mov ip, pc', 'b 1f', f'.size {name}, .-{name}'])
        if (i+1) % 510 == 0 or i+1 == len(entries):
            gates.extend(['1: bx pc', 'nop', '.arm', 'b nds_gate', '.thumb'])
    (args.out/'entries.S').write_text('\n'.join(gates)+'\n')
    boundary = 'uint16_t' if len(entries) <= 65535 else 'unsigned'
    header = [f'#define RESTORE_ON_RETURN {int(restore)}', f'#define LAYOUT_ID 0x{report["layout_id"]:08x}u',
              f'#define SLOT_COUNT {slots}', f'#define SLOT_BYTES {limit}',
              f'#define SMALL_COUNT {small}', f'#define SMALL_BYTES {unit}',
              f'#define PAGES_PER_SLOT {pages}', '#define NDS_WORD_CHECKSUM 1',
              f'#define MAX_DEPTH {depth}', f'#define BANK_COUNT {len(banks)}',
              f'#define ENTRY_COUNT {len(entries)}', f'static const {boundary} first[BANK_COUNT+1] = {{0,']
    end_index = 0
    for members in banks.values():
        end_index += len(members)
        header.append(f'    {end_index},')
    if pack_hot or clusters:
        # Bound the resident cost even when a game has thousands of banks.
        prefix = []
        for i, members in enumerate(banks.values()):
            if i >= 256 or len(prefix) == 512:
                break
            prefix.extend([str(i)] * min(len(members), 512 - len(prefix)))
        header.extend(['};', f'#define PREFIX_COUNT {len(prefix)}',
                       'static const uint8_t prefix_bank[PREFIX_COUNT] = {', ','.join(prefix)])
    header.extend(['};', 'static const bool locked[BANK_COUNT] = {'])
    header.extend('    true,' if b in preload else '    false,' for b in banks)
    if hints:
        header.extend(['};', f'#define PREFETCH_COUNT {len(hints)}',
                       'static const uint16_t prefetch_rules[PREFETCH_COUNT][3] = {'])
        header.extend(f'    {{{anchor}, {start}, {end}}},' for anchor, start, end in hints)
        header.extend(['};', 'static const uint16_t prefetch_banks[] = {', ','.join(map(str, targets))])
    (args.out/'layout.h').write_text('\n'.join(header)+'\n};\n' +
                                    f"#define NDS_LITERAL_BYTES {report.get('literals', {}).get('bytes', 0)}\n")


def pack(args):
    report = json.loads((args.out/'plan.json').read_text())
    cfg = report['config']
    members = {b: {} for b in report['order']}
    for e in report['entries']:
        members[e['bank']][e['name']] = e['calls']
    graph = conflicts(members, cfg.get('preload', []), report['routes'], cfg.get('noIo', []))
    verify(capacity_graph(graph, cfg), report.get('colors'), cfg['slots'])
    layout = {k: v for k, v in report.items() if k not in ('layout_id', 'trace')}
    require(report.get('layout_id') == int(hashlib.sha256(json.dumps(layout, sort_keys=True).encode()).hexdigest()[:8], 16),
            'NDS170 stale layout certificate')
    elf = Elf(args.image, 2)
    symbols = {name: value for name, value, *_ in elf.symbols if name}
    index = elf.names.index('.ovpayload')
    data = elf.data(index)
    require(elf.headers[index][3] == 0x08000000, 'NDS140 payload VMA')
    pos = 0
    banks = {b: bytearray() for b in members}
    offsets = {b: bytearray() for b in members}
    for entry, e in enumerate(report['entries']):
        bank = banks[e['bank']]
        require(len(bank) == e['offset'] and e['size'] % 4 == 0, 'NDS140 entry alignment')
        addr = symbols[e['name']] & ~1
        require(0x02001000 <= addr < 0x02380000, 'NDS140 gate outside main RAM')
        capture, branch = elf.read('HH', elf.address(addr, 4))
        end = addr + 4 * min(510-entry%510, len(report['entries'])-entry)
        switch, jump = elf.read('II', elf.address(end, 8))
        target = 0xea000000 | (((symbols['nds_gate'] - end - 12) >> 2) & 0xffffff)
        require(capture == 0x46fc and branch == (0xe000 | (((end-addr-6) >> 1) & 2047)) and
                addr == symbols['nds_entries'] + 4*entry + 8*(entry//510) and
                symbols[e['name']] & 1 and switch == 0x46c04778 and jump == target,
                f'NDS140 gate identity mismatch for {e["name"]}')
        offsets[e['bank']].extend(struct.pack('<I', len(bank)))
        body = data[pos:pos+e['size']]
        require(fingerprint(body, e['literals']) == e['signature'],
                f'NDS140 unexpected instruction change in {e["name"]}')
        # The input objects are disassembled separately. The only appended
        # instructions are fixed Thumb-to-ARM veneers followed by data.
        start = (e['original'] + 3) & ~3
        require(start <= len(body) and (len(body)-start) % 12 == 0 and
                all(body[i:i+8] == b'\x78\x47\xc0\x46\x04\xf0\x1f\xe5'
                    for i in range(start, len(body), 12)), 'NDS140 malformed call veneer')
        bank.extend(body)
        pos += e['size']
    require(pos == len(data), 'NDS140 payload padding or link-time veneers')
    packed = bytearray()
    if 'literals' in report:
        packed.extend((args.out/'literals.bin').read_bytes())
        require(hashlib.sha256(packed).hexdigest() == report['literals']['sha256'],
                'NDS140 changed ROM literals')
    directory = bytearray()
    for b, body in banks.items():
        body.extend(offsets[b])
        require(len(body) == report['sizes'][b] <= cfg['bytes'], 'NDS140 size mismatch')
        checksum = 2166136261
        if report.get('wordChecksum'):
            for word, in struct.iter_unpack('<I', body):
                checksum = ((checksum ^ word)*16777619) & 0xffffffff
        else:
            for byte in body:
                checksum = ((checksum ^ byte)*16777619) & 0xffffffff
        # A cartridge transfers complete sectors. Align each bank so a
        # refill never needs an extra sector for an unaligned first byte.
        packed.extend(bytes((-len(packed)) % 512))
        directory.extend(struct.pack('<III', len(packed), len(body), checksum))
        packed.extend(body)
    base = symbols['nds_directory']
    offset = elf.address(base, len(directory))
    require(elf.raw[offset:offset+4] == b'BANK', 'NDS140 missing resident directory')
    elf.raw[offset:offset+len(directory)] = directory
    # The raw bank archive has no executable VMA. Its original mapping
    # symbols cannot describe the interleaved veneer words and pointers.
    # Keep it for inspection as data after verifying each linked body.
    struct.pack_into('<I', elf.raw, elf.start + 40*index + 8, elf.headers[index][2] & ~4)
    args.image.write_bytes(elf.raw)
    if 'nds_events' in symbols:
        report['trace'] = {k: symbols[k] for k in ('nds_events', 'nds_count', 'nds_dropped', 'nds_layout')}
        report['trace']['capacity'] = next(s[2] // 4 for s in elf.symbols if s[0] == 'nds_events')
        (args.out/'plan.json').write_text(json.dumps(report, indent=2))
    (args.out/'rom').mkdir(exist_ok=True)
    (args.out/'rom'/'banks.bin').write_bytes(packed)
    print(f'{len(packed)} bytes in NitroFS, {len(directory)} directory bytes')


def profile(args):
    report = json.loads((args.out/'plan.json').read_text())
    layout = report['trace']
    ram = args.image.read_bytes()
    require(len(ram) == 4194304, 'Expected a raw 4 MiB DS main RAM dump')

    def read(name, index=0):
        offset = layout[name] - 0x02000000 + 4 * index
        require(0 <= offset <= len(ram)-4, 'Trace outside RAM')
        return struct.unpack_from('<I', ram, offset)[0]

    require(read('nds_layout') == report['layout_id'], 'Trace layout mismatch')
    count = read('nds_count')
    require(0 < count <= layout['capacity'] and not read('nds_dropped'), 'Empty or truncated trace')
    weights = defaultdict(int)
    stack = []
    events = []
    for i in range(count):
        event = read('nds_events', i)
        if event == 0x40000000:
            require(stack, 'Unmatched return')
            events.append(dict(exit=stack.pop()))
        else:
            e = report['entries'][event & 0x7fffffff]
            weights[e['name']] += 1
            stack.append(e['name'])
            events.append(dict(enter=e['name'], bank=e['bank'], miss=bool(event >> 31)))
    require(not stack, 'Capture at a quiescent boundary')
    config = report['config']
    used = {e['bank'] for e in events if 'enter' in e}
    loads = [e['bank'] for e in events if e.get('miss')]
    sizes = report['sizes']
    # Gate misses do not include synchronous caller restoration. Use the
    # device byte counter for total I/O, including partial restores.
    summary = dict(working_set_bytes=sum(sizes[b] for b in used),
                   distinct_banks=len(used), gate_misses=len(loads),
                   gate_load_bytes=sum(sizes[b] for b in loads),
                   cache_bytes=report['summary']['cache'])
    (args.out/'working-set.json').write_text(json.dumps(summary, indent=2))
    config['weights'] = dict(weights)
    (args.out/'profile.json').write_text(json.dumps(config, indent=2))
    (args.out/'events.json').write_text(json.dumps(events, indent=2))


def verify_rom(args):
    # A cartridge can be hundreds of MiB. Only the executable, directory
    # and bank ranges are needed for validation, even on a full image.
    with args.image.open('rb') as image:
        require(image.seek(0, 2) >= 0x200, 'NDS100 truncated ROM header')
        with mmap.mmap(image.fileno(), 0, access=mmap.ACCESS_READ) as rom:
            verify_image(args, rom)


def verify_image(args, rom):
    start, entry, dest, length = struct.unpack_from('<4I', rom, 0x20)
    require(start >= 0x200 and dest == 0x02004000 and dest <= entry < dest + length and
            0 < length <= 0x2bc000 and start + length <= len(rom),
            'NDS100 invalid packaged ARM9 range')
    arm7, pc, base, size7 = struct.unpack_from('<4I', rom, 0x30)
    require(start + length <= arm7 and arm7 + size7 <= len(rom) and
            0x02380000 <= base <= pc < base + size7 <= 0x02400000,
            'NDS180 invalid packaged ARM7 range')
    if args.elf:
        elf = Elf(args.elf, 2)
        end = 0
        for offset, load, size, _, _ in segments(elf):
            if size and dest <= load < 0x02400000:
                pos = start + load - dest
                require(pos + size <= start + length and rom[pos:pos+size] == elf.raw[offset:offset+size],
                        f'NDS100 packaged ARM9 differs from ELF at {load:#x}')
                end = max(end, load + size)
        require(end == dest + length, 'NDS100 packaged ARM9 length differs from ELF')
    if args.static:
        return
    payload = (args.out/'rom'/'banks.bin').read_bytes()
    fat, size = struct.unpack_from('<II', rom, 0x48)
    require(size >= 8 and size % 8 == 0 and arm7 + size7 <= fat and fat + size <= len(rom),
            'NDS140 invalid NitroFS allocation table')
    names, length = struct.unpack_from('<II', rom, 0x40)
    end = names + length
    require(arm7 + size7 <= names and length >= 9 and end <= fat, 'NDS140 invalid NitroFS names')
    offset, index, directories = struct.unpack_from('<IHH', rom, names)
    require(0 < directories <= 4096 and 8*directories <= offset < length, 'NDS140 invalid NitroFS root')
    pos = names + offset
    bank = None
    while pos < end and rom[pos]:
        tag = rom[pos]
        pos += 1
        n = tag & 127
        require(n and pos+n <= end, 'NDS140 malformed NitroFS name')
        if tag & 128:
            pos += 2
        else:
            require(index < size//8, 'NDS140 invalid NitroFS index')
            if rom[pos:pos+n] == b'banks.bin':
                require(bank is None, 'NDS140 duplicate bank file')
                bank = index
            index += 1
        pos += n
    require(pos < end and bank is not None, 'NDS140 missing bank file')
    a, b = struct.unpack_from('<II', rom, fat + 8*bank)
    require(fat + size <= a < b <= len(rom) and b-a == len(payload) and rom[a:b] == payload,
            'NDS140 invalid packaged bank extent or content')


def segments(elf):
    ph, = elf.read('I', 28)
    stride, count = elf.read('HH', 42)
    for i in range(count):
        kind, offset, addr, load, size, memory, flags, _ = elf.read('8I', ph+i*stride)
        if kind == 1 and not flags & 0x100000:
            yield offset, load, size, addr, memory


def budget(args):
    elf = Elf(args.image, 2)
    boot = high = 0
    for _, load, size, addr, memory in segments(elf):
        if size and 0x02004000 <= load < 0x02400000:
            boot = max(boot, load+size-0x02004000)
        if 0x02000000 <= addr < 0x02400000:
            high = max(high, addr+memory)
    require(boot and high, 'NDS100 unknown ARM9 layout')
    remaining = 0x02380000-high
    print(f'ARM9 boot {boot} B, main RAM available below 0x02380000: {remaining} B')
    require(boot <= 0x2bc000, f'NDS100 boot overflow by {boot-0x2bc000} B')
    symbols = {name: value for name, value, *_ in elf.symbols if name}
    reserve = args.reserve
    for name in ('_nativeaot_memory_size', '__stacksize__'):
        require(name in symbols, f'NDS180 missing host reservation {name}')
        value = elf.read('I', elf.address(symbols[name], 4))[0]
        require(value > 0, f'NDS180 empty host reservation {name}')
        reserve += value
    require(args.reserve > 0 and reserve <= remaining,
            f'NDS110 runtime reserve {reserve} B, available {remaining} B')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(required=True)
    p = sub.add_parser('plan')
    p.add_argument('--rules', type=Path, required=True)
    p.add_argument('--script', type=Path)
    p.add_argument('--emit', action='store_true')
    p.add_argument('objects', nargs='+', type=Path)
    p.set_defaults(run=plan)
    for name, run in [('pack', pack), ('budget', budget), ('verify-rom', verify_rom), ('profile', profile)]:
        cmd = sub.add_parser(name)
        cmd.add_argument('image', type=Path)
        cmd.set_defaults(run=run)
        if name == 'budget':
            cmd.add_argument('--reserve', type=int, required=True)
        elif name == 'verify-rom':
            mode = cmd.add_mutually_exclusive_group(required=True)
            mode.add_argument('--out', type=Path)
            mode.add_argument('--static', action='store_true')
            cmd.add_argument('--elf', type=Path)
        else:
            cmd.add_argument('--out', type=Path, required=True)
    p.add_argument('--out', type=Path, required=True)
    args = parser.parse_args()
    require(not getattr(args, 'emit', False) or args.script, '--emit requires --script')
    args.run(args)


if __name__ == '__main__':
    try:
        main()
    except (ValueError, KeyError, OSError, struct.error, IndexError, re.error) as error:
        sys.exit(f'ARM9 overlay error: {error}')
