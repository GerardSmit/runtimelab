#!/usr/bin/env python3
"""Give PSP import stubs an o32 entry point.

The firmware (and PPSSPP's HLE) takes arguments in the Sony EABI layout:
integers in a0-a3 then t0-t3, floats in $f12-$f19, nothing on the stack.
o32 callers put words 4 and up on the stack and route floats differently.

For every stub in the SDK archives this script compares both layouts using
the prototype from the SDK headers. When they differ, the stub symbol is
renamed to __eabi_<name> and a small shim named <name> moves the arguments
into the EABI registers and jumps to the stub. Stubs without a prototype and
variadic stubs get the integer shim (stack words 4-7 into t0-t3), which is
right for any all-integer argument list up to 8 words.
"""
import argparse
import json
import os
import re
import subprocess
import sys

GPR = ['$4', '$5', '$6', '$7', '$8', '$9', '$10', '$11']

INT_TYPES = {
    'char', 'signed char', 'unsigned char', 'short', 'short int', 'unsigned short',
    'unsigned short int', 'int', 'signed int', 'signed', 'unsigned int', 'unsigned',
    'long', 'long int', 'unsigned long', 'unsigned long int', '_Bool',
}
WIDE_TYPES = {
    'long long', 'long long int', 'unsigned long long', 'unsigned long long int',
    'double', 'long double',
}


def run(cmd):
    return subprocess.run(cmd, check=True, capture_output=True, text=True).stdout


TYPEDEFS = {}


def classify(t):
    """'w' word, 'd' doubleword in GPRs, 'f' float, 's' aggregate, 'v' void."""
    t = re.sub(r'\b(const|volatile|restrict|__restrict)\b', '', t).strip()
    t = re.sub(r'\s+', ' ', t)
    if t in TYPEDEFS:
        return classify(TYPEDEFS[t])
    if '*' in t or '[' in t or '(' in t:
        return 'w'
    if t == 'void':
        return 'v'
    if t == 'float':
        return 'f'
    if t in WIDE_TYPES:
        return 'd'
    if t in INT_TYPES or t.startswith('enum '):
        return 'w'
    return 's'


def o32_layout(kinds):
    """Location of each argument for an o32 caller: ('gpr', n), ('fpr', n) or ('stack', offset)."""
    locs, slot = [], 0
    for i, k in enumerate(kinds):
        if k == 'd':
            slot += slot & 1
            locs.append(('gpr', slot) if slot < 4 else ('stack', slot * 4))
            slot += 2
            continue
        if k == 'f' and (i == 0 or (i == 1 and kinds[0] == 'f')):
            locs.append(('fpr', 12 + 2 * i))
        else:
            locs.append(('gpr', slot) if slot < 4 else ('stack', slot * 4))
        slot += 1
    return locs


def eabi_layout(kinds):
    """Location of each argument for the Sony EABI (single float)."""
    locs, gpr, fpr = [], 0, 0
    for k in kinds:
        if k == 'f':
            locs.append(('fpr', 12 + fpr) if fpr < 8 else None)
            fpr += 1
        elif k == 'd':
            gpr += gpr & 1
            locs.append(('gpr', gpr) if gpr + 2 <= 8 else None)
            gpr += 2
        else:
            locs.append(('gpr', gpr) if gpr < 8 else None)
            gpr += 1
    return locs


def shim_moves(kinds):
    """Instructions that turn the o32 argument layout into the EABI one, or None if equal.

    EABI never places an argument at a higher register than o32 does, so the
    moves below cannot overwrite a source that is still needed: FPR moves first
    (they read GPRs that later moves overwrite), then GPR moves in argument
    order, then stack loads.
    """
    src, dst = o32_layout(kinds), eabi_layout(kinds)
    if None in dst:
        raise ValueError('argument does not fit in EABI registers')
    if src == dst:
        return None
    fmoves, gmoves, loads = [], [], []
    for k, s, d in zip(kinds, src, dst):
        if s == d:
            continue
        words = 2 if k == 'd' else 1
        for w in range(words):
            if d[0] == 'fpr':
                if s[0] == 'fpr':
                    fmoves.append(f'mov.s\t$f{d[1]}, $f{s[1]}')
                elif s[0] == 'gpr':
                    fmoves.append(f'mtc1\t{GPR[s[1]]}, $f{d[1]}')
                else:
                    fmoves.append(f'lwc1\t$f{d[1]}, {s[1]}($sp)')
            elif s[0] == 'gpr':
                gmoves.append(f'move\t{GPR[d[1] + w]}, {GPR[s[1] + w]}')
            elif s[0] == 'stack':
                loads.append(f'lw\t{GPR[d[1] + w]}, {s[1] + 4 * w}($sp)')
            else:
                raise ValueError('float argument passed in an FPR to a GPR slot')
    return fmoves + gmoves + loads


INT_SHIM = [f'lw\t{GPR[4 + i]}, {16 + 4 * i}($sp)' for i in range(4)]


def callback_body(kinds):
    """Instructions that call `fn` from an EABI caller with the o32 layout, or None if equal.

    o32 never places an argument at a lower register than EABI does, so GPR
    moves run in reverse argument order. Stack stores go first and FPR to FPR
    moves last, after every FPR source has been read.
    """
    src, dst = eabi_layout(kinds), o32_layout(kinds)
    if None in src:
        raise ValueError('argument does not fit in EABI registers')
    if src == dst:
        return None
    stores, gmoves, fgmoves, fmoves, top = [], [], [], [], 16
    for k, s, d in zip(kinds, src, dst):
        if s == d:
            continue
        for w in range(2 if k == 'd' else 1):
            if d[0] == 'stack':
                top = max(top, d[1] + 4 * w + 4)
                if s[0] == 'fpr':
                    stores.append(f'swc1\t$f{s[1]}, {d[1]}($sp)')
                else:
                    stores.append(f'sw\t{GPR[s[1] + w]}, {d[1] + 4 * w}($sp)')
            elif d[0] == 'gpr':
                if s[0] == 'fpr':
                    fgmoves.append(f'mfc1\t{GPR[d[1]]}, $f{s[1]}')
                else:
                    gmoves.append(f'move\t{GPR[d[1] + w]}, {GPR[s[1] + w]}')
            else:
                fmoves.append(f'mov.s\t$f{d[1]}, $f{s[1]}')
    frame = (top + 4 + 7) & ~7
    return frame, stores + gmoves[::-1] + fgmoves + fmoves


def callback_macro(name, kinds):
    frame, moves = callback_body(kinds)
    lines = ['.pushsection .text', '.set push', '.set noreorder', '.set noat', '.globl " #name "', '.ent " #name "',
             '" #name ":', f'addiu $sp, $sp, -{frame}', f'sw $ra, {frame - 4}($sp)']
    # The o32 argument slots are the bottom of this frame.
    lines += moves
    lines += ['jal " #fn "', 'nop', f'lw $ra, {frame - 4}($sp)', 'jr $ra', f'addiu $sp, $sp, {frame}',
              '.end " #name "', '.set pop', '.popsection']
    asm = '\\n'.join(l.replace('\t', ' ') for l in lines)
    # The declaration gives `name` the type of the callback, so that C and C++ see the adapter that the assembly
    # defines. The asm label keeps C++ from mangling the name.
    return (f'/* Declares `name` as an EABI {name} and wraps the o32 function `fn` in it. */\n'
            f'#define PSP_O32_CALLBACK_{name}(name, fn) \\\n'
            f'    extern __typeof__(*({name})0) name __asm__(#name); \\\n'
            f'    __asm__("{asm}\\n")\n')


def split_function_type(t):
    """'ret (params)' -> ret. Finds the parameter list that closes at the end."""
    depth = 0
    for i in range(len(t) - 1, -1, -1):
        if t[i] == ')':
            depth += 1
        elif t[i] == '(':
            depth -= 1
            if depth == 0:
                return t[:i].strip()
    return t


def param_kinds_from_string(params):
    out, depth, cur = [], 0, ''
    for ch in params:
        if ch == ',' and depth == 0:
            out.append(cur.strip())
            cur = ''
            continue
        depth += ch in '(['
        depth -= ch in ')]'
        cur += ch
    if cur.strip():
        out.append(cur.strip())
    return [classify(p) for p in out if p not in ('void', '...')]


def collect_prototypes(clang, includes, header_dir):
    headers = sorted(h for h in os.listdir(header_dir)
                     if h.endswith('.h') and h != 'as_reg_compat.h')
    src = ''.join(f'#include <{h}>\n' for h in headers)
    cmd = [clang, '--target=mipsel-unknown-elf', '-mcpu=mips2', '-mabi=32', '-msingle-float',
           '-mno-abicalls', '-G0', '-fsyntax-only', '-ferror-limit=0', '-D_PSP_FW_VERSION=600',
           '-Xclang', '-ast-dump=json', '-x', 'c', '-']
    for inc in includes:
        cmd += ['-isystem', inc]
    cmd += ['-I', header_dir]
    p = subprocess.run(cmd, input=src, capture_output=True, text=True)
    if p.returncode != 0:
        sys.exit('clang failed to parse the SDK headers:\n' + p.stderr[:4000])
    ast = json.loads(p.stdout)
    protos, callbacks = {}, {}
    for node in ast.get('inner', []):
        if node.get('kind') == 'TypedefDecl':
            TYPEDEFS[node['name']] = node['type'].get('desugaredQualType', node['type']['qualType'])
    for node in ast.get('inner', []):
        if node.get('kind') == 'FunctionDecl' and 'name' in node:
            ftype = node['type'].get('desugaredQualType', node['type']['qualType'])
            params = [classify(c['type'].get('desugaredQualType', c['type']['qualType']))
                      for c in node.get('inner', []) if c.get('kind') == 'ParmVarDecl']
            protos[node['name']] = {
                'params': params,
                'ret': classify(split_function_type(ftype)),
                'variadic': bool(node.get('variadic')),
                'type': node['type']['qualType'],
            }
        if node.get('kind') == 'TypedefDecl':
            t = node['type'].get('desugaredQualType', node['type']['qualType'])
            m = re.match(r'^.*\(\*\)\((.*)\)$', t)
            if m:
                callbacks[node['name']] = (t, param_kinds_from_string(m.group(1)))
    return protos, callbacks


def stubs_in(objdump, archive):
    """[(member, symbol)] for every function in .sceStub.text, in archive order."""
    out = run([objdump, '-t', archive])
    syms, member = [], None
    for line in out.splitlines():
        m = re.match(r'^(\S+):\s+file format ', line)
        if m:
            member = m.group(1)
            continue
        m = re.match(r'^[0-9a-f]{8} (.{7}) (\S+)\s+[0-9a-f]{8} (\S+)$', line)
        if m and m.group(2) == '.sceStub.text' and m.group(1)[0] == 'g' and m.group(1)[6] == 'F':
            syms.append((member, m.group(3)))
    return syms


def shim_source(name, moves):
    body = '\n'.join(f'\t{m}' for m in moves)
    return (f'\t.set\tnoreorder\n\t.set\tnoat\n'
            f'\t.section\t.text.{name},"ax",@progbits\n'
            f'\t.globl\t{name}\n\t.type\t{name}, @function\n\t.ent\t{name}\n'
            f'{name}:\n{body}\n\tj\t__eabi_{name}\n\tnop\n'
            f'\t.end\t{name}\n\t.size\t{name}, .-{name}\n')


def check_callbacks(args, types, sdk_include):
    """Compiles the callback macros as C and C++: each must declare its adapter with the type of the callback.

    One instance per macro of the SDK header, plus a synthetic callback with float and stack arguments, since the
    SDK has none with floats. The sources are only assembled, so the handlers are left undefined.
    """
    headers = {}
    for name in types:
        for h in sorted(os.listdir(sdk_include)):
            if h.endswith('.h') and h != 'as_reg_compat.h':
                with open(os.path.join(sdk_include, h), errors='replace') as f:
                    if re.search(rf'typedef[^;]*\b{name}\b', f.read()):
                        headers[name] = h
                        break
    synthetic = ['f', 'w', 'w', 'w', 'w', 'f', 'w']
    src = ['#include <pspkernel.h>']
    src += [f'#include <{h}>' for h in sorted(set(headers.values()))]
    src += ['#include <psp-o32-callback.h>',
            'typedef float (*PspO32CheckCallback)(float, int, int, int, int, float, int);',
            callback_macro('PspO32CheckCallback', synthetic).rstrip('\n')]
    for name in sorted(types) + ['PspO32CheckCallback']:
        src += [f'extern __typeof__(*({name})0) handler_{name};',
                f'PSP_O32_CALLBACK_{name}(adapter_{name}, handler_{name});',
                f'{name} check_{name} = adapter_{name};']
    path = os.path.join(args.work, 'callback-check.c')
    with open(path, 'w') as f:
        f.write('\n'.join(src) + '\n')
    for compiler, language in ((args.cc, 'c'), (args.cxx or args.cc, 'c++')):
        subprocess.run([compiler, '-x', language, '-O2', '-Wall', '-Werror', '-D_PSP_FW_VERSION=600',
                        '-I', sdk_include, '-c', path, '-o', os.path.join(args.work, f'callback-check-{language}.o')],
                       check=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--sdk', required=True, help='o32 psp/sdk directory (include/ and lib/)')
    ap.add_argument('--sysinclude', action='append', default=[], help='newlib and clang header dirs')
    ap.add_argument('--clang', required=True)
    ap.add_argument('--cc', required=True, help='o32 C compiler used to assemble the shims')
    ap.add_argument('--cxx', help='o32 C++ compiler that checks the callback macros as C++')
    ap.add_argument('--binutils', required=True, help='prefix such as /path/bin/psp-')
    ap.add_argument('--work', required=True)
    ap.add_argument('--report', required=True)
    args = ap.parse_args()

    protos, callbacks = collect_prototypes(args.clang, args.sysinclude, os.path.join(args.sdk, 'include'))
    os.makedirs(args.work, exist_ok=True)
    libdir = os.path.join(args.sdk, 'lib')
    report, counts = [], {}
    for lib in sorted(os.listdir(libdir)):
        if not lib.endswith('.a'):
            continue
        archive = os.path.join(libdir, lib)
        stubs = stubs_in(args.binutils + 'objdump', archive)
        if not stubs or any(n.startswith('__eabi_') for _, n in stubs):
            continue
        work = os.path.join(args.work, lib)
        os.makedirs(work, exist_ok=True)
        shimmed = {}
        for member, name in stubs:
            p = protos.get(name)
            if p is None:
                kind, moves = 'noproto', INT_SHIM
            elif p['ret'] == 's' or 's' in p['params']:
                kind, moves = 'aggregate', None
            elif p['variadic']:
                kind, moves = 'variadic', INT_SHIM
            else:
                try:
                    moves = shim_moves(p['params'])
                    kind = 'same' if moves is None else ('float' if 'f' in p['params'] else 'int')
                except ValueError:
                    kind, moves = 'stackargs', None
            counts[kind] = counts.get(kind, 0) + 1
            report.append(f'{lib}\t{name}\t{kind}\t{p["type"] if p else "?"}')
            if moves is not None:
                shimmed.setdefault(member, []).append((name, moves))
        if not shimmed:
            continue
        members = run([args.binutils + 'ar', 't', archive]).split()
        if any(members.count(m) > 1 for m in shimmed):
            sys.exit(f'{lib}: duplicate member names, cannot replace members in place')
        # The shim goes into the stub's own member. A separate member would be pulled
        # in a later archive pass, and its stub would land outside its module's group
        # in .sceStub.text, which psp-fixup-imports cannot handle.
        subprocess.run([args.binutils + 'ar', 'x', archive] + list(shimmed), cwd=work, check=True)
        for member, entries in shimmed.items():
            obj = os.path.join(work, member)
            renames = os.path.join(work, member + '.syms')
            with open(renames, 'w') as f:
                f.write(''.join(f'{n} __eabi_{n}\n' for n, _ in entries))
            subprocess.run([args.binutils + 'objcopy', f'--redefine-syms={renames}', obj], check=True)
            asm = os.path.join(work, member + '.shim.S')
            with open(asm, 'w') as f:
                f.write(''.join(shim_source(n, mv) for n, mv in entries))
            subprocess.run([args.cc, '-c', asm, '-o', asm + '.o'], check=True)
            subprocess.run([args.binutils + 'ld', '-r', obj, asm + '.o', '-o', obj + '.merged'], check=True)
            os.replace(obj + '.merged', obj)
        subprocess.run([args.binutils + 'ar', 'r', archive] + list(shimmed), cwd=work, check=True)

    bad = [r for r in report if r.split('\t')[2] in ('aggregate', 'stackargs')]
    cb, macros, macro_types = [], [], []
    for name, (t, kinds) in sorted(callbacks.items()):
        if 's' in kinds:
            cb.append(f'{name}\t{t}\tunsupported')
            continue
        try:
            if callback_body(kinds) is not None:
                macros.append(callback_macro(name, kinds))
                macro_types.append(name)
                cb.append(f'{name}\t{t}\tPSP_O32_CALLBACK_{name}')
        except ValueError:
            cb.append(f'{name}\t{t}\tunsupported')
    with open(os.path.join(args.sdk, 'include', 'psp-o32-callback.h'), 'w') as f:
        f.write('/* Generated by gen-stub-shims.py. EABI to o32 adapters for firmware callbacks\n'
                '   whose argument layouts differ. Usage at file scope:\n'
                '   PSP_O32_CALLBACK_<Type>(handler_eabi, handler); then pass handler_eabi. */\n'
                '#ifndef PSP_O32_CALLBACK_H\n#define PSP_O32_CALLBACK_H\n')
        f.write(''.join(macros))
        f.write('#endif\n')
    check_callbacks(args, macro_types, os.path.join(args.sdk, 'include'))
    with open(args.report, 'w') as f:
        f.write('# archive\tstub\tshim\tprototype\n')
        f.write('\n'.join(report) + '\n')
        f.write('# callback types whose EABI and o32 layouts differ\n')
        f.write('\n'.join(cb) + '\n')
    print('stubs:', ', '.join(f'{k}={v}' for k, v in sorted(counts.items())))
    print('callback types with a different layout:', len(cb))
    for line in bad:
        print('unsupported (no shim):', line)
    for line in cb:
        print('callback:', line)


if __name__ == '__main__':
    main()
