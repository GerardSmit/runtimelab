# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Split the frozen region after LLVM has exposed every direct literal use (overlay_literal)."""

import re
import struct


def pack_records(strings, order):
    """Keep first uses close together without changing identity or pinning more strings."""
    records = bytearray(b'STR1')
    targets = {}
    # Checksums guide ordering only. A collision, a deleted string or a
    # partial profile cannot substitute one literal for another.
    if order:
        rank = {key: i for i, key in enumerate(order)}
        strings = sorted(strings, key=lambda item: rank.get(item[2], len(order)))
    for name, text, checksum in strings:
        targets[name] = len(records)
        records.extend(struct.pack('<II', len(text)//2 - 1, checksum))
        records.extend(text)
        records.extend(bytes(-len(records) % 4))
    return records, targets


def split_literals(objects, out, read_elf, require, order=(), absolute=2):
    """absolute is the backend's 32-bit absolute data relocation (R_ARM_ABS32 by default)."""
    tokens, pinned = set(), set()
    frozen = header = None
    for path in objects:
        elf = read_elf(path, 1)
        for src, table in elf.rels.items():
            for pos, ref in struct.iter_unpack('<II', elf.data(table)):
                name = elf.symbols[ref >> 8][0]
                if name.startswith('__Rom_'):
                    require(ref & 255 == absolute and elf.read('I', elf.headers[src][4]+pos)[0] == 0,
                            'OVL140 invalid literal token relocation')
                    tokens.add('__Str_' + name[6:])
                elif name.startswith('__Str_'):
                    pinned.add(name)
                elif name == '__FrozenSegmentStart':
                    require(header is None and elf.names[src] == '.data.__ReadyToRunHeader' and ref & 255 == absolute,
                            'OVL140 unexpected frozen region reference')
                    header = path, elf.headers[src][4]+pos
        if '.data.__FrozenSegmentStart' in elf.names:
            require(frozen is None, 'OVL140 multiple frozen regions')
            frozen = path
    if not tokens:
        return {}, ''
    require(frozen and header, 'OVL140 missing frozen region')
    elf = read_elf(frozen, 1)
    section = elf.names.index('.data.__FrozenSegmentStart')
    data = elf.data(section)
    reloc = elf.rels[section]
    refs = dict(struct.iter_unpack('<II', elf.data(reloc)))
    require(len(refs)*8 == len(elf.data(reloc)) and not any(data[-4:]),
            'OVL140 malformed frozen region')
    symbols = sorted((elf.symbols[i][1], i, elf.symbols[i][0]) for i in elf.owners[section])
    resident, strings, names = bytearray(), [], []
    offsets, relocated = {}, {}
    for j, (addr, index, name) in enumerate(symbols):
        if not addr:
            offsets[index] = 0
            continue
        start = addr - 4
        end = symbols[j+1][0] - 4 if j+1 < len(symbols) else len(data)-4
        require(0 <= start < end <= len(data)-4, 'OVL140 invalid frozen object boundary')
        if name in tokens:
            require(re.fullmatch(r'__Str_[a-zA-Z0-9_]*', name), 'OVL140 invalid literal name')
            names.append(name)
            if name not in pinned:
                length, = struct.unpack_from('<I', data, addr+4)
                size = (length+1)*2
                ref = refs.pop(addr, 0)
                require(ref & 255 == absolute and elf.symbols[ref >> 8][0] == '__MethodTable_String' and
                        not any(data[start:addr+4]) and end-start == ((14+length*2+3) & ~3) and
                        not any(data[addr+8+size-2:end]), 'OVL140 invalid frozen string')
                text = data[addr+8:addr+8+size]
                checksum = 2166136261
                for byte in text:
                    checksum = ((checksum ^ byte)*16777619) & 0xffffffff
                strings.append((name, text, checksum))
                continue
        offsets[index] = len(resident)+4
        for pos in range(start, end, 4):
            if pos in refs:
                # Remap the source of each pointer, leaving its target symbolic.
                relocated[len(resident)+pos-start] = refs.pop(pos)
        resident.extend(data[start:end])
    records, targets = pack_records(strings, order)
    assignments = [f'__Rom_{name[6:]} = {targets.get(name, name)};' for name in names]
    require(len(assignments) == len(tokens) and len(records) < 0x02000000, 'OVL140 invalid ROM literal set')
    resident.extend(bytes(4))
    # Every reference into the segment must use a named symbol. Local section
    # offsets or pointers hidden in the discarded bytes cannot be rebased.
    require(section not in elf.blocked and not refs,
            'OVL140 unsupported frozen relocation')
    for _, index, _ in symbols:
        pos = elf.sym_start + 16*index
        if index in offsets:
            struct.pack_into('<II', elf.raw, pos+4, offsets[index], len(resident))
        else:
            struct.pack_into('<IIBBH', elf.raw, pos+4, 0, 0, 0x11, 0, 0)
    elf.replace(section, resident)
    elf.replace(reloc, b''.join(struct.pack('<II', p, r) for p, r in sorted(relocated.items())))
    elf.redirect(frozen, {})
    path, pos = header
    raw = bytearray(path.read_bytes())
    require(struct.unpack_from('<III', raw, pos-8) == (206, len(data), 0), 'OVL140 unexpected frozen header')
    struct.pack_into('<I', raw, pos-4, len(resident))
    path.write_bytes(raw)
    (out/'literals.bin').write_bytes(records)
    return dict(count=len(strings), bytes=len(records), saved=len(data)-len(resident)), '\n'.join(assignments)
