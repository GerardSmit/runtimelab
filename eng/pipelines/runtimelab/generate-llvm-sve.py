#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Generate fixed-128-bit managed SVE recipes from CoreLib's ACLE descriptions."""

import argparse
from collections import defaultdict
from dataclasses import dataclass, replace
from itertools import product
from pathlib import Path
import re
import runpy
import subprocess


ROOT = Path(__file__).resolve().parents[3]
SOURCE = ROOT / "src/libraries/System.Private.CoreLib/src/System/Runtime/Intrinsics/Arm"
JIT = ROOT / "src/coreclr/jit"
BOUNDS = ROOT / "src/coreclr/tools/aot/ILCompiler.LLVM/Compiler/LlvmIntrinsicILProvider.Sve.cs"
FAMILIES = ("Sve", "Sve2", "SveSha3", "SveSm4")

ELEMENTS = {
    "byte": ("Byte", "uint8_t", "u8"),
    "sbyte": ("SByte", "int8_t", "s8"),
    "short": ("Int16", "int16_t", "s16"),
    "ushort": ("UInt16", "uint16_t", "u16"),
    "int": ("Int32", "int32_t", "s32"),
    "uint": ("UInt32", "uint32_t", "u32"),
    "long": ("Int64", "int64_t", "s64"),
    "ulong": ("UInt64", "uint64_t", "u64"),
    "float": ("Single", "float32_t", "f32"),
    "double": ("Double", "float64_t", "f64"),
    "bool": ("Boolean", "bool", ""),
    "void": ("Void", "void", ""),
    "SveMaskPattern": ("SveMaskPattern", "uint8_t", ""),
    "SvePrefetchType": ("SvePrefetchType", "uint8_t", ""),
}

DOC = re.compile(r"(?:<para>)?\s*(\w+(?: \w+)?)\s+(sv[\w\[\]_]+)\s*\((.*?)\)")
METHOD = re.compile(r"^\s*public static (?:new )?(?:unsafe )?(.+?) (\w+)\((.*)\)$")
ATTRIBUTE = re.compile(r"\[ConstantExpected(?:\(([^\]]*)\))?\]")
TYPE = re.compile(r"^(.+?\*?)\s*(\w+)$")


@dataclass(frozen=True)
class Shape:
    key: str
    c_type: str
    suffix: str
    count: int = 0

    @property
    def bits(self):
        return int(self.suffix[1:])


def shape(managed):
    if managed.endswith("*"):
        element = shape(managed[:-1])
        return Shape("P" + element.key, element.c_type + "*", element.suffix)
    if managed.startswith("("):
        items = [item.split()[0] for item in split_parameters(managed[1:-1])]
        assert all(item == items[0] for item in items), managed
        vector = shape(items[0])
        size = len(items)
        return Shape(f"T{size}{vector.key}", f"{vector.c_type[:-2]}x{size}_t", vector.suffix, size)
    vector = re.fullmatch(r"Vector<(\w+)>", managed)
    if vector:
        token, c_type, suffix = ELEMENTS[vector[1]]
        return Shape("V128" + token, "sv" + c_type, suffix, 1)
    return Shape(*ELEMENTS[managed])


@dataclass(frozen=True)
class Method:
    key: str
    name: str
    result: Shape
    args: tuple
    docs: tuple
    immediates: tuple

    @property
    def uses_ffr(self):
        return "Ffr" in self.name or "FirstFaulting" in self.name or "NonFaulting" in self.name


def methods(families):
    for family in families:
        docs = []
        for line in (SOURCE / (family + ".cs")).read_text().splitlines():
            if line.lstrip().startswith("///"):
                docs.extend(DOC.findall(line[3:].strip("/ ")))
                continue
            if line.lstrip().startswith("["):
                continue
            match = METHOD.fullmatch(line.split("=>")[0].strip())
            if match:
                result, name, parameters = match.groups()
                args = []
                immediates = []
                for position, parameter in enumerate(split_parameters(parameters)):
                    immediate = ATTRIBUTE.search(parameter)
                    parameter = ATTRIBUTE.sub("", parameter).split("=")[0].strip()
                    managed, arg_name = parameter.rsplit(None, 1)
                    if immediate:
                        immediates.append((position, arg_name, immediate[1] or ""))
                    args.append(shape(managed))
                scope = family + ("_Arm64" if line.startswith("            ") else "")
                key = "_".join([scope, name] + [arg.key for arg in args])
                yield Method(key, name, shape(result), tuple(args), tuple(docs), tuple(immediates))
            docs.clear()


def immediate_range(method, position, name, bounds):
    def bound(label, default):
        match = re.search(rf"{label}\s*=\s*(?:\(\w+\)\()?(-?\d+)", bounds)
        return int(match[1]) if match else default

    arg = method.args[position]
    vectors = [arg for arg in method.args if arg.count]
    if arg.key == "SveMaskPattern":
        return range(32)
    if arg.key == "SvePrefetchType":
        return range(16)
    if name == "rotation":
        return range(2 if method.name.startswith("Add") else 4)
    if name == "scale":
        return range(1, 17)
    if name in ("index", "rightIndex"):
        lanes = (512 if method.name == "DuplicateSelectedScalarToVector" else 128) // vectors[-1].bits
        if "DotProduct" in method.name:
            lanes //= 4
        if "RotateComplex" in method.name:
            lanes //= 2
        return range(bound("Min", 0), bound("Max", lanes - 1) + 1)
    if method.name == "TrigonometricMultiplyAddCoefficient":
        return range(8)
    if method.name == "XorRotateRight":
        return range(1, method.result.bits + 1)
    if method.name.startswith("Shift"):
        if method.name.startswith("ShiftLeft"):
            return range(bound("Min", 0), bound("Max", min(arg.bits for arg in vectors) - 1) + 1)
        if "Narrowing" in method.name:
            maximum = min(arg.bits for arg in vectors) if "Odd" in method.name else vectors[-1].bits // 2
        else:
            maximum = method.result.bits
        return range(bound("Min", 1), bound("Max", maximum) + 1)
    raise ValueError(f"No immediate bounds for {method.key}: {name}")


def acle_parameter(text):
    text = text.replace("const ", "").strip()
    match = TYPE.fullmatch(text)
    if not match:
        raise ValueError(text)
    return match[1].replace(" ", ""), match[2]


def bitcast(expression, source, target):
    return expression if source == target else f"svreinterpret_{target}_{source}({expression})"


def to_predicate(expression, arg):
    suffix = "s" + arg.suffix[1:]
    value = bitcast(expression, arg.suffix, suffix)
    return f"svcmpne_n_{suffix}(svptrue_b8(), {value}, 0)"


def from_predicate(expression, result):
    suffix = "u" + result.suffix[1:]
    value = f"svdup_n_{suffix}_z({expression}, -1)"
    return bitcast(value, suffix, result.suffix)


def expression(method, values, signatures):
    # The managed overloads use the mask and carry in a different position
    # from ACLE. Keep the operand order of the managed ARM64 instructions.
    if method.name.startswith("AddCarryWidening"):
        op = "svadclb" if method.name.endswith("Even") else "svadclt"
        return f"{op}_{method.result.suffix}(a2, a0, a1)"
    if method.name.startswith("BitwiseSelect"):
        op = {"BitwiseSelect": "svbsl", "BitwiseSelectLeftInverted": "svbsl1n",
              "BitwiseSelectRightInverted": "svbsl2n"}[method.name]
        return f"{op}_{method.result.suffix}(a1, a2, a0)"
    if method.name.startswith("CreateTrueMask"):
        return from_predicate(f"svptrue_pat_b{method.result.bits}({values[0]})", method.result)
    if method.name == "CreateBreakPropagateMask":
        pg = f"svptrue_b{method.result.bits}()"
        left, right = (to_predicate(f"a{i}", arg) for i, arg in enumerate(method.args))
        return from_predicate(f"svbrkn_b_z({pg}, {left}, {right})", method.result)
    if method.name == "XorAcross" and method.result.bits == 8:
        suffix = method.result.suffix
        return f"svdup_n_{suffix}_z(svptrue_pat_b8(SV_VL1), __builtin_reduce_xor((Fixed_{suffix})a0))"
    if method.name in ("ConditionalExtractAfterLastActiveElement", "ConditionalExtractLastActiveElement") and method.result.count:
        suffix = method.result.suffix
        pg = to_predicate("a0", method.args[0])
        op = "svclasta" if "After" in method.name else "svclastb"
        scalar = f"{op}_n_{suffix}({pg}, svlastb_{suffix}(svptrue_pat_b{method.result.bits}(SV_VL1), a1), a2)"
        return f"svdup_n_{suffix}_z(svptrue_pat_b{method.result.bits}(SV_VL1), {scalar})"

    candidates = []
    immediate_names = {position: name for position, name, _ in method.immediates}
    for _, name, params in method.docs:
        name = name.replace("[", "").replace("]", "")
        if name.startswith(("svlasta_n_", "svlastb_n_")):
            name = name.replace("_n_", "_")
        name = name.replace("svwhilehi_", "svwhilegt_").replace("svwhilehs_", "svwhilege_")
        if name not in signatures:
            continue
        result, types = signatures[name]
        types = [] if types == ["void"] else types
        parameters = [acle_parameter(arg)[1] for arg in split_parameters(params) if arg != "void"]
        if len(types) != len(parameters):
            continue
        c_args = list(zip(types, parameters))
        args = []
        position = 0
        score = 0
        for ty, parameter in c_args:
            if ty == "svbool_t":
                remaining_args = len(method.args) - position
                remaining_native = len(c_args) - len(args)
                if remaining_native > remaining_args:
                    args.append("svptrue_b8()")
                    continue
                if position < len(method.args) and method.args[position].count == 1:
                    args.append(to_predicate(f"a{position}", method.args[position]))
                    position += 1
                    continue
            if position == len(method.args):
                break
            if parameter == "pattern" and immediate_names.get(position) == "scale":
                value = values[position + 1]
                args.append(str(value))
                position += 1
                continue
            if parameter == "imm_factor" and immediate_names.get(position) == "pattern":
                value = values[position - 1]
                args.append(str(value))
                position += 1
                continue
            arg = method.args[position]
            value = str(values[position]) if position in values else f"a{position}"
            if immediate_names.get(position) == "rotation":
                value = str(90 * (values[position] * 2 + 1 if method.name.startswith("Add") else values[position]))
            if ty == arg.c_type:
                score += 2
            elif arg.count == 1 and (target := next((suffix for _, c, suffix in ELEMENTS.values() if ty == "sv" + c), "")):
                if arg.bits != int(target[1:]):
                    break
                value = bitcast(value, arg.suffix, target)
            elif arg.count == 1 and ty == arg.c_type[2:]:
                value = f"svlastb_{arg.suffix}(svptrue_pat_b{arg.bits}(SV_VL1), {value})"
            elif arg.count or ty.startswith("sv") and ty.endswith("_t") or ("*" in arg.c_type) != ("*" in ty):
                if position not in values:
                    break
            elif "*" in ty:
                value = f"({ty}){value}"
            args.append(value)
            position += 1
        if len(args) != len(c_args) or position != len(method.args):
            continue
        if result == method.result.c_type:
            score += 4
        if method.name == "Scatter" and len(method.args) == 4:
            name = name.replace("offset_", "index_")
        if method.name.startswith("Compare") and "_wide_" in name:
            name = name.replace("_wide_", "_")
            args[-1] = bitcast("a1", method.args[1].suffix, method.args[0].suffix)
        if method.name.endswith("ByActiveElementCount") and method.args[0].count == 0:
            # Scalar SQINCP/SQDECP widen a 32-bit value before saturation.
            name = name.replace("_n_u64_", "_n_s64_").replace("_n_u32_", "_n_s64_").replace("_n_s32_", "_n_s64_")
            if method.args[0].bits == 32:
                args[0] = "(int32_t)a0"
        value = f"{name}({', '.join(args)})"
        if result == "svbool_t" and method.result.count == 1:
            value = from_predicate(value, method.result)
        elif method.result.count == 1 and not result.startswith("sv"):
            # Scalar reductions and extracts put their result in the bottom lane.
            value = f"svdup_n_{method.result.suffix}_z(svptrue_pat_b{method.result.bits}(SV_VL1), {value})"
        elif method.result.count == 1 and result != method.result.c_type:
            target = next((suffix for _, c, suffix in ELEMENTS.values() if result == "sv" + c), "")
            if not target or int(target[1:]) != method.result.bits:
                continue
            value = bitcast(value, target, method.result.suffix)
        elif method.result.count > 1 and result != method.result.c_type:
            continue
        score += 1 if name.endswith("_x") else 0
        candidates.append((score, value))
    if not candidates:
        raise ValueError(f"No ACLE signature matches {method.key}")
    return max(candidates, key=lambda candidate: candidate[0])[1]


def emit(method, index, signatures):
    parameter_count = len(method.args) + 1 + method.uses_ffr
    signature = ", ".join(f"void *p{i}" for i in range(parameter_count))
    yield f"void emit{index}({signature}) {{"
    immediate_positions = {position for position, _, _ in method.immediates}
    for i, t in enumerate(method.args):
        if t.count:
            args = [f"read_{t.suffix}((char *)p{i+1} + {j * 16})" for j in range(t.count)]
            load = args[0] if t.count == 1 else f"svcreate{t.count}_{t.suffix}({', '.join(args)})"
            yield f"    {t.c_type} a{i} = {load};"
        else:
            yield f"    {t.c_type} a{i}; __builtin_memcpy(&a{i}, p{i+1}, sizeof(a{i}));"
    if method.result.key != "Void":
        yield f"    {method.result.c_type} r;"
    ffr = f"p{parameter_count - 1}"
    if method.uses_ffr and method.name != "SetFfr":
        saved = f"svcmpne_n_u8(svptrue_b8(), read_u8({ffr}), 0)"
        if method.name.startswith("GetFfr"):
            yield f"    r = {from_predicate(saved, method.result)};"
            yield f"    write_{method.result.suffix}(p0, r);"
            yield "}"
            return
        yield f"    svwrffr({saved});"
    text = "" if method.result.key == "Void" else "r = "
    if immediate_positions:
        bounds = [immediate_range(method, *imm) for imm in method.immediates]
        shift = [8 * i for i in range(len(bounds))]
        control = " | ".join(f"((unsigned)a{position} << {bits})"
                             for (position, _, _), bits in zip(method.immediates, shift))
        yield f"    switch ({control}) {{"
        for values in product(*bounds):
            selector = sum(value << bits for value, bits in zip(values, shift))
            operands = dict(zip((position for position, _, _ in method.immediates), values))
            if any(method.args[position].key == "SvePrefetchType" and value >= 14 for position, value in operands.items()):
                # The last two encodings are reserved prefetch hints.
                yield f"    case {selector}: break;"
            else:
                yield f"    case {selector}: {text}{expression(method, operands, signatures)}; break;"
        yield "    default: __builtin_unreachable(); }"
    else:
        yield f"    {text}{expression(method, {}, signatures)};"
    if method.uses_ffr:
        yield f"    write_u8({ffr}, svdup_n_u8_z(svrdffr(), -1));"
    if method.result.count == 1:
        yield f"    write_{method.result.suffix}(p0, r);"
    elif method.result.count > 1:
        for j in range(method.result.count):
            yield f"    write_{method.result.suffix}((char *)p0 + {j * 16}, svget{method.result.count}_{method.result.suffix}(r, {j}));"
    elif method.result.key != "Void":
        yield "    __builtin_memcpy(p0, &r, sizeof(r));"
    yield "}"


def storage_helpers():
    yield "#include <arm_sve.h>"
    # Marker slots have no alignment guarantee. Copy their fixed-width
    # representation before converting to and from the ACLE sizeless types.
    for _, c_type, suffix in ELEMENTS.values():
        if not suffix:
            continue
        yield f"typedef sv{c_type} Fixed_{suffix} __attribute__((arm_sve_vector_bits(128)));"
        yield f"static inline sv{c_type} read_{suffix}(const void *p) {{"
        yield f"    Fixed_{suffix} value; __builtin_memcpy(&value, p, sizeof(value)); return value;"
        yield "}"
        yield f"static inline void write_{suffix}(void *p, sv{c_type} value) {{"
        yield f"    Fixed_{suffix} fixed = value; __builtin_memcpy(p, &fixed, sizeof(fixed));"
        yield "}"


def bounds_source(entries):
    groups = defaultdict(list)
    for method in entries:
        for immediate in method.immediates:
            bounds = immediate_range(method, *immediate)
            groups[(bounds.start, bounds.stop - 1)].append((method.key, immediate[0]))
    lines = [
        "// Licensed to the .NET Foundation under one or more agreements.",
        "// The .NET Foundation licenses this file to you under the MIT license.",
        "",
        "// To regenerate this file, run eng/pipelines/runtimelab/generate-llvm-sve.py.",
        "",
        "namespace ILCompiler",
        "{",
        "    public sealed partial class LlvmIntrinsicILProvider",
        "    {",
        "        internal static (int min, int max) SveBounds(string op, int arg) => (op, arg) switch",
        "        {",
    ]
    for (lo, hi), keys in sorted(groups.items()):
        lines.append(" or\n".join(f'            ("{key}", {arg})' for key, arg in sorted(keys)) + f" => ({lo}, {hi}),")
    return "\n".join(lines + [
        "            _ => (0, 255),",
        "        };",
        "    }",
        "}",
        "",
    ])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--clang", default="clang", help="Path to Clang 22")
    parser.add_argument("--inventory", action="store_true", help="List signatures and immediate bounds")
    parser.add_argument("--emit-c", type=Path, help="Write the ACLE wrappers to a file for inspection")
    args = parser.parse_args()
    resource = subprocess.check_output([args.clang, "-print-resource-dir"], text=True).strip()
    header = (Path(resource) / "include/arm_sve.h").read_text()
    signatures = {name: (result, [value.replace("const ", "").replace(" ", "")
                                  for value in arguments.split(",")])
                  for result, name, arguments in re.findall(r"^(\w+)\s+(sv\w+)\(([^()]*)\);", header, re.M)}
    entries = []
    code = list(storage_helpers())
    for method in methods(FAMILIES):
        code.extend(emit(method, len(entries), signatures))
        entries.append(method)
    if args.inventory:
        for method in entries:
            bounds = [immediate_range(method, *imm) for imm in method.immediates]
            print(method.key, len(method.args) + method.uses_ffr, *((bound.start, bound.stop - 1) for bound in bounds))
    elif args.emit_c:
        args.emit_c.write_text("\n".join(code))
    else:
        clang = subprocess.run(
            [args.clang, "-target", "aarch64-none-elf", "-march=armv9-a+sve2+sve2-sha3+sve2-sm4",
             "-msve-vector-bits=128", "-ffreestanding", "-O1", "-Werror", "-S", "-emit-llvm", "-x", "c", "-", "-o", "-"],
            input="\n".join(code), check=True, text=True, stdout=subprocess.PIPE,
        )
        # The recipes that use FFR have an additional pointer to the caller's saved state.
        recipe_entries = [replace(method, args=method.args + (None,)) if method.uses_ffr else method for method in entries]
        recipes = recipe_source(recipe_entries, clang.stdout, "Sve")
        recipes = recipes.replace("generate-llvm-avx512.py", "generate-llvm-sve.py", 1)
        (JIT / "llvmsverecipepack.inl").write_text(recipes)
        BOUNDS.write_text(bounds_source(entries))


if __name__ == "__main__":
    split_parameters = runpy.run_path(str(Path(__file__).with_name("generate-llvm-advsimd.py")))["split_parameters"]
    recipe_source = runpy.run_path(str(Path(__file__).with_name("generate-llvm-avx512.py")))["recipe_source"]
    main()
