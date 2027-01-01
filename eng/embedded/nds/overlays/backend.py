#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""The Nintendo DS (ARM9) backend of the code overlay planner (eng/embedded/overlays/planner.py).

Banks hold position-independent ARMv5TE Thumb bodies, entered through Thumb gates that branch
to overlay_gate (gate.S). The packed banks are banks.bin in the game's NitroFS image.
"""

import mmap
import re
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2]/'overlays'))
from planner import Elf, require  # noqa: E402

NAME = 'DS'
MACHINE, MACHINE_NAME = 40, 'ARM'
# ARM exception index sections hold no callable pointers.
UNWIND_SECTION = 0x70000001
# R_ARM_THM_CALL, R_ARM_CALL, R_ARM_JUMP24 and R_ARM_THM_JUMP24.
CALL_RELOCATIONS = (10, 28, 29, 30)
# R_ARM_ABS32, the relocation of literal tokens and frozen object pointers.
ABSOLUTE_RELOCATION = 2

# Cache geometry for rules that leave it out. Keep the slots and the runtime
# reserve (GC window, stacks and native allocations) within main RAM.
DEFAULTS = dict(slots=4, bytes=8192, depth=64, reserve=1114112)
# Main RAM available to the ARM9 image, the cache and the runtime reserve.
MEMORY_LIMIT = 0x380000
# The packed payload is linked at this address outside every load segment.
PAYLOAD_ADDRESS = 0x08000000
# A cartridge transfers 512-byte sectors.
SECTOR_BYTES = 512
STORAGE, STORAGE_FILE = 'NitroFS', 'banks.bin'
# A raw dump of main RAM, read by the profile command.
RAM_BASE, RAM_SIZE = 0x02000000, 4194304
# bx pc / nop / ldr pc,[pc,#-4] / .word target
VENEER_BYTES = 12
# Gates are grouped by 510 behind one ARM bridge.
GATE_GROUP = 510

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
                f'OVL130 unsafe relocation {kind} in {elf.names[i]}')
        if kind != 10:
            relocations.extend(struct.pack('<II', pos, ref))
            continue
        require(body[pos:pos+4] == b'\xff\xf7\xfe\xff' and info >> 4 and name,
                f'OVL130 unsupported Thumb call to {name}')
        if not HELPER.fullmatch(name):
            calls.add(name)
        if local is not None and name in local:
            # The caller pins the entire bank, including the target. A
            # suspended bank is restored at the same address before return.
            delta = local[name] - pos - 4
            require(delta % 2 == 0 and -(1 << 22) <= delta < (1 << 22),
                    'OVL140 local call out of range')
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
        require(0 <= delta < 1 << 22, 'OVL140 veneer out of range')
        struct.pack_into('<HH', body, pos, 0xf000 | (delta >> 12), 0xf800 | ((delta >> 1) & 2047))

    # Scan only instruction ranges (LLVM marks literal pools with $d).
    marks = sorted((elf.symbols[j][1], elf.symbols[j][0][:2]) for j in elf.owners[i]
                   if elf.symbols[j][0].startswith('$'))
    require(marks and marks[0] == (0, '$t'), 'OVL130 expected Thumb mapping symbols')
    marks.append((elf.headers[i][5], ''))
    local_calls = set()
    starts = set()
    for (pos, mode), (end, _) in zip(marks, marks[1:]):
        if mode == '$d':
            continue
        require(mode == '$t', 'OVL130 mixed ARM/Thumb body')
        while pos < end:
            starts.add(pos)
            op, = struct.unpack_from('<H', body, pos)
            if restore:
                # Literal loads copy values. ADR or a high-register operation
                # reading PC can expose an address into the suspended body.
                reads_pc = (op & 0xf800 == 0xa000 or
                            (op & 0xfc00 == 0x4400 and (op >> 3) & 15 == 15))
                require(not reads_pc, f'OVL130 code address materialized by {elf.names[i]}')
            if op & 0xf800 == 0xf000:
                require(pos+4 <= end and body[pos+3] >= 0xf8, 'OVL130 unsupported BLX')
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
    require(local_calls <= starts and patched <= starts, 'OVL130 call outside Thumb instructions')
    return body, relocations, calls


def gate_bytes(count):
    return 4*count + 8*((count + GATE_GROUP - 1)//GATE_GROUP)


def gate_source(names):
    """Resident Thumb gates that capture their address and enter overlay_gate in ARM state."""
    gates = ['.syntax unified', '.thumb', '.section .text.overlay_gates,"ax"', '.balign 4',
             '.global overlay_entries', 'overlay_entries:']
    for i, name in enumerate(names):
        name = '"' + name + '"'
        gates.extend([f'.global {name}', f'.type {name}, %function', '.thumb_func', f'{name}:',
                      'mov ip, pc', 'b 1f', f'.size {name}, .-{name}'])
        if (i+1) % GATE_GROUP == 0 or i+1 == len(names):
            gates.extend(['1: bx pc', 'nop', '.arm', 'b overlay_gate', '.thumb'])
    return '\n'.join(gates)+'\n'


def link_script(script, payloads, reserve):
    """Extend Calico's ARM9 linker script with the runtime reserve and the unmapped payload."""
    require('LENGTH = 0x27c000' in script, 'Unexpected Calico linker script')
    script = script.replace('LENGTH = 0x27c000', 'LENGTH = 0x2bc000')
    end = script.rindex('}')
    return script[:end] + f'''
    ASSERT(__heap_start_ntr + {reserve} <= 0x02380000, "OVL110 insufficient runtime reserve")
    .ovpayload {PAYLOAD_ADDRESS:#010x} : {{ {payloads} }} :NONE
}}
'''


def check_gate(elf, symbols, entry, count, name):
    """Check the linked gate of an entry: its address, capture, branch and ARM bridge."""
    addr = symbols[name] & ~1
    require(0x02001000 <= addr < 0x02380000, 'OVL140 gate outside main RAM')
    capture, branch = elf.read('HH', elf.address(addr, 4))
    end = addr + 4 * min(GATE_GROUP-entry % GATE_GROUP, count-entry)
    switch, jump = elf.read('II', elf.address(end, 8))
    target = 0xea000000 | (((symbols['overlay_gate'] - end - 12) >> 2) & 0xffffff)
    require(capture == 0x46fc and branch == (0xe000 | (((end-addr-6) >> 1) & 2047)) and
            addr == symbols['overlay_entries'] + 4*entry + 8*(entry//GATE_GROUP) and
            symbols[name] & 1 and switch == 0x46c04778 and jump == target,
            f'OVL140 gate identity mismatch for {name}')


def check_veneers(body, start):
    """The only instructions appended to a body are fixed Thumb-to-ARM veneers followed by data."""
    require(start <= len(body) and (len(body)-start) % VENEER_BYTES == 0 and
            all(body[i:i+8] == b'\x78\x47\xc0\x46\x04\xf0\x1f\xe5'
                for i in range(start, len(body), VENEER_BYTES)), 'OVL140 malformed call veneer')


def verify_rom(args, backend=None):
    # A cartridge can be hundreds of MiB. Only the executable, directory
    # and bank ranges are needed for validation, even on a full image.
    with args.image.open('rb') as image:
        require(image.seek(0, 2) >= 0x200, 'OVL100 truncated ROM header')
        with mmap.mmap(image.fileno(), 0, access=mmap.ACCESS_READ) as rom:
            verify_image(args, rom)


def verify_image(args, rom):
    start, entry, dest, length = struct.unpack_from('<4I', rom, 0x20)
    require(start >= 0x200 and dest == 0x02004000 and dest <= entry < dest + length and
            0 < length <= 0x2bc000 and start + length <= len(rom),
            'OVL100 invalid packaged ARM9 range')
    arm7, pc, base, size7 = struct.unpack_from('<4I', rom, 0x30)
    require(start + length <= arm7 and arm7 + size7 <= len(rom) and
            0x02380000 <= base <= pc < base + size7 <= 0x02400000,
            'OVL180 invalid packaged ARM7 range')
    if args.elf:
        elf = Elf(args.elf, 2, sys.modules[__name__])
        end = 0
        for offset, load, size, _, _ in segments(elf):
            if size and dest <= load < 0x02400000:
                pos = start + load - dest
                require(pos + size <= start + length and rom[pos:pos+size] == elf.raw[offset:offset+size],
                        f'OVL100 packaged ARM9 differs from ELF at {load:#x}')
                end = max(end, load + size)
        require(end == dest + length, 'OVL100 packaged ARM9 length differs from ELF')
    if args.static:
        return
    payload = (args.out/'rom'/STORAGE_FILE).read_bytes()
    fat, size = struct.unpack_from('<II', rom, 0x48)
    require(size >= 8 and size % 8 == 0 and arm7 + size7 <= fat and fat + size <= len(rom),
            'OVL140 invalid NitroFS allocation table')
    names, length = struct.unpack_from('<II', rom, 0x40)
    end = names + length
    require(arm7 + size7 <= names and length >= 9 and end <= fat, 'OVL140 invalid NitroFS names')
    offset, index, directories = struct.unpack_from('<IHH', rom, names)
    require(0 < directories <= 4096 and 8*directories <= offset < length, 'OVL140 invalid NitroFS root')
    pos = names + offset
    bank = None
    while pos < end and rom[pos]:
        tag = rom[pos]
        pos += 1
        n = tag & 127
        require(n and pos+n <= end, 'OVL140 malformed NitroFS name')
        if tag & 128:
            pos += 2
        else:
            require(index < size//8, 'OVL140 invalid NitroFS index')
            if rom[pos:pos+n] == STORAGE_FILE.encode():
                require(bank is None, 'OVL140 duplicate bank file')
                bank = index
            index += 1
        pos += n
    require(pos < end and bank is not None, 'OVL140 missing bank file')
    a, b = struct.unpack_from('<II', rom, fat + 8*bank)
    require(fat + size <= a < b <= len(rom) and b-a == len(payload) and rom[a:b] == payload,
            'OVL140 invalid packaged bank extent or content')


def segments(elf):
    ph, = elf.read('I', 28)
    stride, count = elf.read('HH', 42)
    for i in range(count):
        kind, offset, addr, load, size, memory, flags, _ = elf.read('8I', ph+i*stride)
        if kind == 1 and not flags & 0x100000:
            yield offset, load, size, addr, memory


def budget(args, backend=None):
    elf = Elf(args.image, 2, sys.modules[__name__])
    boot = high = 0
    for _, load, size, addr, memory in segments(elf):
        if size and 0x02004000 <= load < 0x02400000:
            boot = max(boot, load+size-0x02004000)
        if 0x02000000 <= addr < 0x02400000:
            high = max(high, addr+memory)
    require(boot and high, 'OVL100 unknown ARM9 layout')
    remaining = 0x02380000-high
    print(f'ARM9 boot {boot} B, main RAM available below 0x02380000: {remaining} B')
    require(boot <= 0x2bc000, f'OVL100 boot overflow by {boot-0x2bc000} B')
    symbols = {name: value for name, value, *_ in elf.symbols if name}
    reserve = args.reserve
    for name in ('_nativeaot_memory_size', '__stacksize__'):
        require(name in symbols, f'OVL180 missing host reservation {name}')
        value = elf.read('I', elf.address(symbols[name], 4))[0]
        require(value > 0, f'OVL180 empty host reservation {name}')
        reserve += value
    require(args.reserve > 0 and reserve <= remaining,
            f'OVL110 runtime reserve {reserve} B, available {remaining} B')


def _verify_rom_options(cmd):
    mode = cmd.add_mutually_exclusive_group(required=True)
    mode.add_argument('--out', type=Path)
    mode.add_argument('--static', action='store_true')
    cmd.add_argument('--elf', type=Path)


def _budget_options(cmd):
    cmd.add_argument('--reserve', type=int, required=True)


# Checks of the linked ELF and the packaged .nds image, run by package-smoke/Smoke.targets.
COMMANDS = {'verify-rom': (_verify_rom_options, verify_rom), 'budget': (_budget_options, budget)}
