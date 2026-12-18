#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Plan and package position-independent ARMv5TE Thumb banks from ILC objects."""

import argparse
from collections import defaultdict
import hashlib
import json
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
            # The original global becomes undefined. All callers (including
            # those in the same partition) bind to the resident ARM gate.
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
                    r'[iu]2[fd]|mem(clr|set|cpy|move)(4|8)?)')


def relocate(elf, i):
    """Turn each linker-relative BL into a local call to an absolute veneer."""
    body = elf.data(i)
    body.extend(bytes(-len(body) % 4))
    relocations = bytearray()
    targets = {}
    calls = set()
    patched = set()
    for pos, ref in struct.iter_unpack('<II', elf.data(elf.rels[i]) if i in elf.rels else b''):
        name, _, _, info, section = elf.symbols[ref >> 8]
        kind = ref & 255
        # A global recursive call is redirected to the same gate. A local
        # address of the body itself would bypass it after an eviction.
        require(pos + 4 <= elf.headers[i][5] and (section != i or kind == 10) and kind in (2, 10, 108),
                f'NDS130 unsafe relocation {kind} in {elf.names[i]}')
        if kind != 10:
            relocations.extend(struct.pack('<II', pos, ref))
            continue
        require(body[pos:pos+4] == b'\xff\xf7\xfe\xff' and info >> 4 and name,
                f'NDS130 unsupported Thumb call to {name}')
        if not HELPER.fullmatch(name):
            calls.add(name)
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
    for (pos, mode), (end, _) in zip(marks, marks[1:]):
        if mode == '$d':
            continue
        require(mode == '$t', 'NDS130 mixed ARM/Thumb body')
        while pos < end:
            op, = struct.unpack_from('<H', body, pos)
            if op & 0xf800 == 0xf000:
                require(pos in patched and pos+4 <= end and body[pos+3] >= 0xf8,
                        'NDS130 unsupported local call or BLX')
                pos += 4
                continue
            # Indirect calls and computed branches may re-enter any bank.
            if (op & 0xff00 == 0x4700 and op != 0x4770) or op & 0xff87 in (0x4487, 0x4687):
                calls.add('*')
            pos += 2
    return body, relocations, calls


def fingerprint(body, offsets):
    normalized = bytearray(body)
    for pos in offsets:
        require(0 <= pos <= len(body)-4 and pos % 4 == 0, 'NDS140 malformed literal relocation')
        normalized[pos:pos+4] = bytes(4)
    return hashlib.sha256(normalized).hexdigest()


def conflicts(banks, preload=()):
    graph = {b: set() for b in banks}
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
                seen.update(owner)
                break
            pending.extend(banks[owner[name]][name])
        for c in {owner[n] for n in seen if n in owner} - {b}:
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


def verify(graph, colors, n):
    for bank, edges in graph.items():
        require(0 <= colors[bank] < n and all(colors[bank] != colors[b] for b in edges),
                f'NDS170 invalid capacity certificate for {bank}')


def group(entries, limit, weights):
    """Pack optional candidates together, keeping frequently visited methods adjacent."""
    automatic = [e for e in entries if e['bank'] is None]
    sizes = {}
    owners = {}
    for e in sorted(automatic, key=lambda e: (-weights.get(e['name'], 0), -e['size'], e['name'])):
        related = {owners[c] for c in e['calls'] if c in owners}
        choices = [b for b in sizes if sizes[b] + e['size'] <= limit]
        if choices:
            bank = max(choices, key=lambda b: (b in related, sizes[b]))
        else:
            bank = f'@{len(sizes)}'
            sizes[bank] = 0
        sizes[bank] += e['size']
        owners[e['name']] = e['bank'] = bank
    return sizes


def plan(args):
    config = json.loads(args.rules.read_text())
    require(set(config) - {'auto', 'weights', 'preload'} == {'slots', 'bytes', 'depth', 'banks', 'reserve'},
            'Expected slots, bytes per slot, depth, reserve and banks')
    slots, limit, depth, reserve = (config[k] for k in ('slots', 'bytes', 'depth', 'reserve'))
    require(all(type(x) is int and x > 0 for x in (slots, limit, depth, reserve)) and
            limit % 32 == 0 and slots <= 255 and depth <= 65535 and
            slots*limit + reserve < 0x380000, 'NDS110 invalid DS memory reservation')
    rules = config['banks']
    auto = config.get('auto')
    weights = config.get('weights', {})
    preload = config.get('preload', [])
    require(isinstance(preload, list) and all(b in rules for b in preload),
            'NDS160 preload requires named banks')
    require(isinstance(rules, dict) and (rules or auto) and
            all(b and not b.startswith('@') and isinstance(v, list) and v for b, v in rules.items()),
            'Empty or reserved bank name')
    require(isinstance(weights, dict) and all(type(w) is int and w >= 0 for w in weights.values()),
            'Expected nonnegative integer method weights')
    resident = {}
    entries = []
    matches = set()
    objects = []
    args.out.mkdir(exist_ok=True, parents=True)
    for path in args.objects:
        require(path.name not in objects, f'Duplicate object {path}')
        require(not args.emit or path.resolve() != (args.out/path.name).resolve(),
                'Do not overwrite original compiler output')
        objects.append(path.name)
        elf = Elf(path, 1)
        changes = {}
        for i, section in enumerate(elf.names):
            if not section.startswith('.text.'):
                continue
            name = section[6:]
            selected = [(b, p) for b in rules for p in rules[b] if re.fullmatch(p, name)]
            if not selected and not (auto and re.fullmatch(auto, name)):
                continue
            require(len(selected) <= 1, f'NDS130 ambiguous entry {name}')
            bank = selected[0][0] if selected else None
            matches.update(selected)
            ids = [j for j in elf.owners[i] if elf.symbols[j][3] >> 4]
            h = elf.headers[i]
            try:
                require(re.fullmatch(r'[\w.]+', name, re.ASCII) and i not in elf.blocked and
                        len(ids) == 1 and h[2] == 6 and h[8] <= 4 and
                        elf.symbols[ids[0]][:2] == (name, 1) and elf.symbols[ids[0]][3] == 0x12,
                        f'NDS130 {name} has aliases, escaped local addresses or unsupported ABI')
                body, relocations, calls = relocate(elf, i)
                literals = [pos for pos, ref in struct.iter_unpack('<II', relocations)]
                signature = fingerprint(body, literals)
                require(len(body) <= limit, f'NDS140 {name} needs {len(body)} bytes, slot {limit}')
            except ValueError as error:
                if selected:
                    raise
                resident[name] = str(error)
                continue
            changes[i] = len(entries), ids[0], body, relocations
            entries.append(dict(name=name, bank=bank, size=len(body), literals=literals, signature=signature,
                                calls=sorted(calls), original=h[5]))
        if args.emit:
            elf.redirect(args.out/path.name, changes)
    missing = [(b, p) for b in rules for p in rules[b] if (b, p) not in matches]
    require(not missing, f'NDS130 unmatched rules {missing}')
    require(entries and len({e['name'] for e in entries}) == len(entries),
            'NDS130 no movable entries or duplicate gate')
    banks = {b: {} for b in rules}
    banks.update({b: {} for b in group(entries, limit, weights)})
    sizes = dict.fromkeys(banks, 0)
    for e in entries:
        b = e['bank']
        e['offset'] = sizes[b]
        sizes[b] += e['size']
        banks[b][e['name']] = e['calls']
    graph = conflicts(banks, preload)
    report = dict(config=config, order=list(banks), sizes=sizes, objects=objects, entries=entries, resident=resident,
                  conflicts={b: sorted(c) for b, c in graph.items()})
    report['summary'] = dict(input_text=sum(e['original'] for e in entries),
                             packed_text=sum(sizes.values()), cache=slots*limit,
                             gates=12*len(entries), directory=12*len(banks),
                             entry_table=8*len(entries))
    print(f"{len(entries)} gates, {len(banks)} banks, {slots*limit} bytes cache, "
          f"{len(resident)} excluded candidates")
    output = args.out/'plan.json'
    output.write_text(json.dumps(report, indent=2))
    for bank, size in sizes.items():
        require(size <= limit, f'NDS140 bank {bank} requires {size} bytes, capacity {limit}')
    colors = color(graph, sizes, slots)
    verify(graph, colors, slots)
    report['colors'] = colors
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
    payloads = '\n'.join(f'KEEP(*(.bank{i}))' for i in range(len(entries)))
    script = script[:end] + f'''
    ASSERT(__heap_start_ntr + {reserve} <= 0x02380000, "NDS110 insufficient runtime reserve")
    .ovpayload 0x08000000 : {{ {payloads} }} :NONE
}}
'''
    (args.out/'bank.ld').write_text(script)
    gates = ['.syntax unified', '.arm', '.section .text.nds_gates,"ax"', '.balign 4']
    for i, e in enumerate(entries):
        name = e['name']
        gates.extend([f'.global {name}', f'.type {name}, %function', f'{name}:',
                      'ldr ip, [pc, #0]', 'b nds_gate', f'.word {i}', f'.size {name}, .-{name}'])
    (args.out/'entries.S').write_text('\n'.join(gates)+'\n')
    bank_ids = {b: i for i, b in enumerate(banks)}
    header = [f'#define LAYOUT_ID 0x{report["layout_id"]:08x}u',
              f'#define SLOT_COUNT {slots}', f'#define SLOT_BYTES {limit}',
              f'#define MAX_DEPTH {depth}', f'#define BANK_COUNT {len(banks)}',
              f'#define ENTRY_COUNT {len(entries)}', 'static const Entry entries[] = {']
    for e in entries:
        header.append('    {%d, %d},' % (bank_ids[e['bank']], e['offset']))
    header.extend(['};', 'static const bool locked[BANK_COUNT] = {'])
    header.extend('    true,' if b in preload else '    false,' for b in banks)
    (args.out/'layout.h').write_text('\n'.join(header)+'\n};\n')


def pack(args):
    report = json.loads((args.out/'plan.json').read_text())
    cfg = report['config']
    members = {b: {} for b in report['order']}
    for e in report['entries']:
        members[e['bank']][e['name']] = e['calls']
    verify(conflicts(members, cfg.get('preload', [])), report['colors'], cfg['slots'])
    elf = Elf(args.image, 2)
    symbols = {name: value for name, value, *_ in elf.symbols if name}
    index = elf.names.index('.ovpayload')
    data = elf.data(index)
    require(elf.headers[index][3] == 0x08000000, 'NDS140 payload VMA')
    pos = 0
    banks = {b: bytearray() for b in members}
    for entry, e in enumerate(report['entries']):
        bank = banks[e['bank']]
        require(len(bank) == e['offset'] and e['size'] % 4 == 0, 'NDS140 entry alignment')
        addr = symbols[e['name']]
        require(0x02001000 <= addr < 0x02380000, 'NDS140 gate outside main RAM')
        load, branch, number = elf.read('III', elf.address(addr, 12))
        target = 0xea000000 | (((symbols['nds_gate'] - addr - 12) >> 2) & 0xffffff)
        require(load == 0xe59fc000 and branch == target and number == entry,
                f'NDS140 gate identity mismatch for {e["name"]}')
        body = data[pos:pos+e['size']]
        require(fingerprint(body, e['literals']) == e['signature'],
                f'NDS140 unexpected instruction change in {e["name"]}')
        bank.extend(body)
        pos += e['size']
    require(pos == len(data), 'NDS140 payload padding or link-time veneers')
    packed = bytearray()
    directory = bytearray()
    for b, body in banks.items():
        require(len(body) == report['sizes'][b] <= cfg['bytes'], 'NDS140 size mismatch')
        checksum = 2166136261
        for byte in body:
            checksum = ((checksum ^ byte)*16777619) & 0xffffffff
        directory.extend(struct.pack('<III', len(packed), len(body), checksum))
        packed.extend(body)
    base = symbols['nds_directory']
    offset = elf.address(base, len(directory))
    require(elf.raw[offset:offset+4] == b'BANK', 'NDS140 missing resident directory')
    elf.raw[offset:offset+len(directory)] = directory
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
    config['weights'] = dict(weights)
    (args.out/'profile.json').write_text(json.dumps(config, indent=2))
    (args.out/'events.json').write_text(json.dumps(events, indent=2))


def verify_rom(args):
    rom = args.image.read_bytes()
    payload = (args.out/'rom'/'banks.bin').read_bytes()
    start, _, dest, length = struct.unpack_from('<4I', rom, 0x20)
    require(dest == 0x02004000 and 0 < length <= 0x2bc000 and start + length <= len(rom),
            'NDS100 invalid packaged ARM9 range')
    fat, size = struct.unpack_from('<II', rom, 0x48)
    require(size == 8 and fat + size <= len(rom), 'NDS140 expected one NitroFS file')
    a, b = struct.unpack_from('<II', rom, fat)
    require(start + length <= a < b <= len(rom) and rom[a:b] == payload,
            'NDS140 invalid packaged bank extent or content')


def budget(args):
    elf = Elf(args.image, 2)
    ph, = elf.read('I', 28)
    stride, count = elf.read('HH', 42)
    boot = high = 0
    for i in range(count):
        kind, _, addr, load, size, memory, flags, _ = elf.read('8I', ph+i*stride)
        if kind != 1 or flags & 0x100000:
            continue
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
        if name in symbols:
            reserve += elf.read('I', elf.address(symbols[name], 4))[0]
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
