#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Regenerate the LLVM AVX-512 recipes from CoreLib's Intel intrinsic descriptions."""

import argparse
from dataclasses import dataclass
from pathlib import Path
import re
import subprocess


ROOT = Path(__file__).resolve().parents[3]
SOURCE = ROOT / "src/libraries/System.Private.CoreLib/src/System/Runtime/Intrinsics/X86"
JIT = ROOT / "src/coreclr/jit"
ELEMENTS = {
    "byte": ("Byte", "unsigned char", 8), "sbyte": ("SByte", "signed char", 8),
    "ushort": ("UInt16", "unsigned short", 16), "short": ("Int16", "short", 16),
    "uint": ("UInt32", "unsigned int", 32), "int": ("Int32", "int", 32),
    "ulong": ("UInt64", "unsigned long long", 64), "long": ("Int64", "long long", 64),
    "float": ("Single", "float", 32), "double": ("Double", "double", 64),
    "FloatComparisonMode": ("FloatComparisonMode", "unsigned char", 8),
    "FloatRoundingMode": ("FloatRoundingMode", "unsigned char", 8),
    "void": ("Void", "void", 0),
}


@dataclass
class Type:
    name: str
    ctype: str
    bits: int
    width: int = 0

    @property
    def prefix(self):
        return "_mm" if self.width == 128 else f"_mm{self.width}"


def parse_type(token):
    if token.endswith("*"):
        return Type("P" + ELEMENTS[token[:-1]][0], "void*", 0)
    vector = re.fullmatch(r"Vector(\d+)<(\w+)>", token)
    if not vector:
        return Type(*ELEMENTS[token])
    width, lane = vector.groups()
    suffix = {"double": "d", "float": ""}.get(lane, "i")
    name, _, bits = ELEMENTS[lane]
    return Type(f"V{width}{name}", f"__m{width}{suffix}", bits, int(width))


@dataclass
class Method:
    key: str
    name: str
    intrinsic: str
    result: Type
    args: list
    immediate: int


AVX512_FAMILIES = ("Avx512F", "Avx512BW", "Avx512CD", "Avx512DQ", "Avx512Vbmi", "Avx512Vbmi2")
AVX10_FAMILIES = ("Avx10v1", "Avx10v2")


def methods(families=AVX512_FAMILIES):
    for family in families:
        scopes = {}
        scope = family
        intrinsic = None
        for line in (SOURCE / (family + ".cs")).read_text().splitlines():
            indent = len(line) - len(line.lstrip())
            declaration = re.search(r"abstract class (\w+)", line)
            if declaration:
                scope = family if indent == 4 else f"{scopes[indent - 4]}_{declaration[1]}"
                scopes[indent] = scope
            match = re.search(r"\b(_mm(?:256|512)?_\w+)\b", line)
            if match:
                intrinsic = match[1]
            if "public static" not in line or "IsSupported" in line or "=>" not in line:
                continue
            scope = scopes[indent - 4]
            signature = re.sub(r"\[ConstantExpected[^\]]*\] ", "", line.split("=>")[0])
            result, name, params = re.search(r"(\S+) (\w+)\((.*)\)", signature).groups()
            args = [parse_type(p.split()[0]) for p in params.split(", ")]
            key = "_".join([scope, name] + [a.name for a in args])
            assert (intrinsic or name == "MoveMask" or family == "Avx10v2") and line.count("ConstantExpected") <= 1, line
            index = line.split("[ConstantExpected")[0].count(",") if "[ConstantExpected" in line else -1
            yield Method(key, name, intrinsic, parse_type(result), args, index)
            intrinsic = None


def call(m, immediate):
    op, name, result = m.intrinsic, m.name, m.result
    args = [f"a{i}" for i in range(len(m.args))]
    if m.immediate != -1:
        args[m.immediate] = str(immediate)
    if m.key.startswith("Avx10v2_"):
        if name.startswith("MinMax"):
            kind = "s" if name.endswith("Scalar") else "p"
            precision = "s" if result.bits == 32 else "d"
            op = f"{result.prefix}_minmax_{kind}{precision}"
        elif name.startswith("ConvertTo"):
            truncation = "t" if "Truncated" in name else ""
            rounding = "_round" if m.immediate != -1 else "_"
            sign = "epi" if name.startswith("ConvertToSByte") else "epu"
            op = f"{result.prefix}_ipcvt{truncation}s{rounding}ps_{sign}8"
        elif name == "MoveScalar":
            vector = "__v4si" if result.bits == 32 else "__v8hi"
            return f"(__m128i)({vector}){{(({vector})a0)[0]}}"
        elif name == "StoreScalar":
            op = "_mm_storeu_si16"
        elif name == "MultipleSumAbsoluteDifferences":
            op = "_mm512_mpsadbw_epu8"
        else:
            raise ValueError(f"Unknown AVX10.2 operation: {m.key}")
    # The managed comparisons produce vector lanes, while Intel's APIs return compact masks.
    if name.startswith("Compare"):
        predicates = {"Equal": 0, "LessThan": 1, "LessThanOrEqual": 2, "Unordered": 3,
                      "NotEqual": 4, "NotLessThan": 5, "NotLessThanOrEqual": 6, "Ordered": 7,
                      "NotGreaterThanOrEqual": 9, "NotGreaterThan": 10, "GreaterThanOrEqual": 13, "GreaterThan": 14}
        if result.ctype.endswith("i"):
            unsigned = "UInt" in result.name or "Byte" in result.name and "SByte" not in result.name
            suffix = ("epu" if unsigned else "epi") + str(result.bits)
            predicate = predicates[name[7:]] & 7
        else:
            suffix = "ps" if result.bits == 32 else "pd"
            predicate = predicates[name[7:]] if name != "Compare" else immediate
        op = f"{result.prefix}_cmp_{suffix}_mask"
        args = ["a0", "a1", str(predicate)]
    # Intel puts the merge input first. Managed masked loads put the address first.
    if name in ("MaskLoad", "MaskLoadAligned", "ExpandLoad"):
        args.reverse()
    if name in ("BlendVariable", "Compress", "Expand", "MaskLoad", "MaskStore", "MaskLoadAligned", "MaskStoreAligned", "ExpandLoad", "CompressStore"):
        i = 2 if name == "BlendVariable" else 1
        mask = m.args[i]
        args[i] = f"{mask.prefix}_movepi{mask.bits}_mask((__m{mask.width}i)a{i})"
        if name == "BlendVariable":
            args.insert(0, args.pop())
            op = op.replace("blendv_", "blend_").replace("epu", "epi")
    if name == "MoveMask":
        op = f"{m.args[0].prefix}_movepi{m.args[0].bits}_mask"
        args[0] = f"(__m{m.args[0].width}i)a0"
    # Normalize spellings used by CoreLib documentation to Clang's intrinsic names.
    op = op.replace("_address_", "_mask_").replace("_value_", "_mask_").replace("_pdd", "_pd")
    if name in ("MaskStore", "CompressStore") and m.args[2].ctype.endswith("i"):
        op = m.args[2].prefix + ("_mask_storeu_epi" if name == "MaskStore" else "_mask_compressstoreu_epi") + str(m.args[2].bits)
    if name.startswith("BroadcastVector") and m.args[0].ctype == "void*":
        width = name[15:18]
        args[0] = f"*(__m{width}{result.ctype[6:]}_u*)a0"
    if name.startswith(("ExtractVector", "InsertVector")):
        insert = name.startswith("Insert")
        part = m.args[1] if insert else result
        kind = "i" if part.ctype.endswith("i") else "f"
        bits = max(part.bits, 32)
        suffix = f"epi{bits}" if kind == "i" else "ps" if part.bits == 32 else "pd"
        op = "_mm512_" + ("insert" if insert else "extract") + f"{kind}{bits}x{part.width // bits}" + ("" if insert else "_" + suffix)
    if name == "Permute4x64":
        op = op.replace("permute4x64", "permutex")
    if name == "PermuteVar4x64" and op == "_mm256_permute4x64_pd":
        op = "_mm256_permutexvar_pd"
    if "permutexvar" in op:
        args.reverse()
    if name == "TernaryLogic":
        op = result.prefix + "_ternarylogic_epi32"
        args[:3] = [f"(__m{result.width}i){a}" for a in args[:3]]
    # Several overloads share documentation with their signed counterparts.
    if name.startswith("ConvertScalarToVector128") and m.args[1].name in ("UInt32", "UInt64"):
        op = op.replace("cvtsi", "cvtu").replace("roundi", "roundu")
    if name == "ConvertToVector512Single" and m.args[0].name == "V512UInt32":
        op = op.replace("roundepi32", "roundepu32")
    if name == "FusedMultiplySubtractAdd" and result.bits == 64:
        op = op.replace("_ps", "_pd")
    if name == "FusedMultiplyAddSubtract" and len(args) == 4:
        op = op.replace("fmaddsub_", "fmaddsub_round_")
    if name in ("GetExponentScalar", "Reciprocal14Scalar", "ReciprocalSqrt14Scalar") and len(args) == 1:
        args.append("a0")
    if name == "ConvertToVector256Double" and op == "_mm512_cvtepu32_pd":
        op = "_mm256_cvtepu32_pd"
    if name in ("GetMantissa", "GetMantissaScalar"):
        args[-1:] = [str(immediate & 3), str(immediate >> 2)]
    if name in ("GetMantissaScalar", "RoundScaleScalar", "ReduceScalar", "SqrtScalar") and len(m.args) == 2:
        args.insert(0, "a0")
    # Clang expresses the subtract/negated variants as FMA with fneg.
    # Sharing that negation across rounding cases flips the sign of a NaN.
    # Encode the sign in the fused instruction, preserving the original operands.
    if name.startswith("FusedMultiply") and len(args) == 4 and (name.startswith("FusedMultiplySubtract") or "Negated" in name):
        opcode, suffix = op.split("_round_")
        mnemonic = "v" + opcode.split("_")[-1] + "213" + suffix
        rounding = ("rn", "rd", "ru", "rz")[immediate - 8]
        return (f'({{ {result.ctype} v = a0; __asm__("{mnemonic} %{{{rounding}-sae%}}, %2, %1, %0" '
                ': "+v"(v) : "v"(a1), "v"(a2)); v; })')
    expr = f"{op}({', '.join(args)})"
    if name == "TernaryLogic":
        expr = f"({result.ctype}){expr}"
    if name.startswith(("Compare", "Classify")):
        expr = f"({result.ctype}){result.prefix}_movm_epi{result.bits}({expr})"
    return expr


def bounds(m):
    t = m.args[m.immediate]
    if t.name == "FloatRoundingMode":
        return 8, 11
    if t.name == "FloatComparisonMode" or m.name in ("MinMax", "MinMaxScalar"):
        return 0, 31
    if m.name.startswith(("GetMantissa", "Range")):
        return 0, 15
    if m.name.startswith(("InsertVector", "ExtractVector")):
        return 0, 512 // int(m.name[-3:]) - 1
    if m.name.startswith("AlignRight") and m.name != "AlignRight":
        return 0, m.result.width // m.result.bits - 1
    if m.name == "Shuffle2x128":
        return 0, 3
    if m.name.startswith("Rotate"):
        return 0, m.result.bits - 1
    return 0, 255


def emit(m, index):
    signature = ", ".join(f"void *p{i}" for i in range(len(m.args) + 1))
    yield f"void emit{index}({signature}) {{"
    for i, t in enumerate(m.args):
        yield f"    {t.ctype} a{i}; __builtin_memcpy(&a{i}, p{i+1}, sizeof(a{i}));"
    if m.result.ctype == "void":
        yield f"    {call(m, 0)};"
    else:
        yield f"    {m.result.ctype} r;"
        if m.immediate == -1:
            yield f"    r = {call(m, 0)};"
        else:
            lo, hi = bounds(m)
            selector = f"a{m.immediate}"
            if m.name.startswith(("InsertVector", "ExtractVector", "AlignRight32", "AlignRight64", "Rotate", "Shuffle2x128")):
                selector += f" & {hi}"
            yield f"    switch ({selector}) {{"
            for value in range(lo, hi + 1):
                yield f"    case {value}: r = {call(m, value)}; break;"
            yield "    default: __builtin_unreachable(); }"
        yield "    __builtin_memcpy(p0, &r, sizeof(r));"
    yield "}"


def source(entries):
    lines = ["#include <immintrin.h>"]
    for i, m in enumerate(entries):
        lines.extend(emit(m, i))
    return "\n".join(lines)


def recipe_source(entries, ir, prefix="Avx512", aliases=None):
    declarations = {}
    for line in ir.splitlines():
        if line.startswith("declare "):
            name = re.search(r"@(\S+?)\(", line)[1]
            assert name.startswith("llvm."), name
            declarations[name] = re.sub(r" #\d+$", "", line)

    functions = dict(re.findall(r"^define [^\n]* @emit(\d+)\([^\n]*\{\n(.*?)^}", ir, re.M | re.S))
    assert len(entries) == len(functions)
    bodies, lookup = {}, {}
    for index, method in enumerate(entries):
        body = re.sub(r" +;.*$", "", functions[str(index)], flags=re.M)
        body = re.sub(r", !tbaa !\d+", "", body).replace("tail call ", "call ")
        body = re.sub(r" #\d+, !srcloc !\d+", "", body)
        metadata = ""
        if "!nontemporal" in body:
            body = re.sub(r"!nontemporal !\d+", "!nontemporal !0", body)
            metadata = "!0 = !{i32 1}\n"
        signature = ", ".join(f"ptr %{i}" for i in range(len(method.args) + 1))
        recipe = f"define void @recipe({signature}) {{\n{body}}}\n"
        names = sorted(set(re.findall(r"@(llvm\.[\w.]+)\(", body)))
        recipe += "".join(declarations[name] + "\n" for name in names) + metadata
        assert method.key not in lookup
        lookup[method.key] = bodies.setdefault(recipe, len(bodies))

    # Keep individual literals within MSVC's limit, including long immediate switches.
    lines = [
        "// Licensed to the .NET Foundation under one or more agreements.",
        "// The .NET Foundation licenses this file to you under the MIT license.",
        "",
        "// Generated by eng/pipelines/runtimelab/generate-llvm-avx512.py.",
        "",
        f"static const char* const {prefix}Fragments[] = {{",
    ]
    first_fragment = len(lines)
    offsets = []
    for recipe in bodies:
        offsets.append(len(lines) - first_fragment)
        for start in range(0, len(recipe), 12000):
            lines.append('R"ir(' + recipe[start:start + 12000] + ')ir",')
    offsets.append(len(lines) - first_fragment)
    lines += ["};", "", f"static const unsigned {prefix}Offsets[] = {{"]
    for i in range(0, len(offsets), 16):
        lines.append("    " + ", ".join(map(str, offsets[i:i + 16])) + ",")
    lines += ["};", "", f"static const IntrinsicRecipeEntry {prefix}Entries[] = {{"]
    lines += [f'    {{"{key}", {index}}},' for key, index in sorted(lookup.items())]
    if aliases:
        lines += ["};", "", f"static const IntrinsicRecipeAlias {prefix}Aliases[] = {{"]
        lines += [f'    {{"{key}", "{alias}"}},' for key, alias in sorted(aliases.items())]
    return "\n".join(lines + ["};", ""])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--clang", default="clang", help="Path to Clang 22")
    parser.add_argument("--avx10", action="store_true", help="Generate AVX10.1 and AVX10.2 recipes")
    args = parser.parse_args()
    entries = list(methods())
    aliases = {}
    if args.avx10:
        existing = {tuple(emit(method, 0)): method.key for method in entries}
        entries = []
        for method in methods(AVX10_FAMILIES):
            alias = existing.get(tuple(emit(method, 0)))
            if alias is None:
                entries.append(method)
            else:
                aliases[method.key] = alias
    clang = subprocess.run(
        [args.clang, "-target", "x86_64-none-elf", "-ffreestanding", "-O1", "-Werror",
         "-mavx512f", "-mavx512bw", "-mavx512vl", "-mavx512cd", "-mavx512dq", "-mavx512vbmi",
         "-mavx512vbmi2", *(["-mavx10.2"] if args.avx10 else []), "-S", "-emit-llvm", "-x", "c", "-", "-o", "-"],
        input=source(entries), check=True, text=True, stdout=subprocess.PIPE,
    )
    prefix = "Avx10" if args.avx10 else "Avx512"
    (JIT / f"llvm{prefix.lower()}recipes.inl").write_text(recipe_source(entries, clang.stdout, prefix, aliases))


if __name__ == "__main__":
    main()
