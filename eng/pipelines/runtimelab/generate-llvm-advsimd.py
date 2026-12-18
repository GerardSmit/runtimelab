#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Generate NativeAOT's LLVM AdvSimd lowering from the Arm ACLE descriptions.

Run with --clang /path/to/clang-22 to regenerate the checked-in IR recipes
and managed immediate bounds. Clang is needed only for regeneration.
"""

import argparse
from collections import defaultdict
from dataclasses import dataclass
from pathlib import Path
import re
import subprocess


ROOT = Path(__file__).resolve().parents[3]
SOURCE = ROOT / "src/libraries/System.Private.CoreLib/src/System/Runtime/Intrinsics/Arm/AdvSimd.cs"
JIT = ROOT / "src/coreclr/jit"
BOUNDS = ROOT / "src/coreclr/tools/aot/ILCompiler.LLVM/Compiler/LlvmIntrinsicILProvider.AdvSimd.cs"

ELEMENTS = {
    "byte": ("Byte", "uint8", 8, "u8"),
    "sbyte": ("SByte", "int8", 8, "s8"),
    "short": ("Int16", "int16", 16, "s16"),
    "ushort": ("UInt16", "uint16", 16, "u16"),
    "int": ("Int32", "int32", 32, "s32"),
    "uint": ("UInt32", "uint32", 32, "u32"),
    "long": ("Int64", "int64", 64, "s64"),
    "ulong": ("UInt64", "uint64", 64, "u64"),
    "float": ("Single", "float32", 32, "f32"),
    "double": ("Double", "float64", 64, "f64"),
}
VECTOR = re.compile(r"Vector(64|128)<(\w+)>")
CTYPE = re.compile(r"(\w+_t|void)\s+(v\w+)\s*\((.*)\)</para>")
METHOD = re.compile(r"^\s*public static (?:unsafe )?(.+?) (\w+)\((.*)\)(?:\s*=>|\s*$)")
ATTRIBUTE = re.compile(r"\[ConstantExpected(?:\(([^\]]*)\))?\]")


def split_parameters(text):
    if not text:
        return []
    result = []
    depth = start = 0
    for index, character in enumerate(text):
        if character in "([":
            depth += 1
        elif character in ")]":
            depth -= 1
        elif character == "," and not depth:
            result.append(text[start:index].strip())
            start = index + 1
    result.append(text[start:].strip())
    return result


def shape(managed):
    if managed.startswith("("):
        types = [item.split()[0] for item in split_parameters(managed[1:-1])]
        assert all(item == types[0] for item in types), managed
        token, ctype, lanes = shape(types[0])
        return f"T{len(types)}{token}", f"{ctype[:-2]}x{len(types)}_t", lanes
    vec = VECTOR.fullmatch(managed)
    if vec:
        width, item = vec.groups()
        token, ctype, bits, _ = ELEMENTS[item]
        lanes = int(width) // bits
        return f"V{width}{token}", f"{ctype}x{lanes}_t", lanes
    if managed.endswith("*"):
        token, ctype, _ = shape(managed[:-1])
        return f"P{token}", f"{ctype}*", 0
    if managed == "void":
        return "Void", managed, 0
    token, ctype, _, _ = ELEMENTS[managed]
    return token, ctype + "_t", 0


@dataclass
class Method:
    key: str
    name: str
    result: str
    parameters: list
    acle: tuple | None
    immediates: list


def methods():
    docs = []
    arm64 = False
    for line in SOURCE.read_text().splitlines():
        if line.startswith("            ///") or line.startswith("        ///"):
            docs.append(line)
            continue
        if line.lstrip().startswith("["):
            continue
        if "public new abstract class Arm64" in line:
            arm64 = True
        if line == "        }":
            arm64 = False
        match = METHOD.match(line)
        if match:
            result, name, args = match.groups()
            parameters = []
            immediates = []
            for index, value in enumerate(split_parameters(args)):
                attr = ATTRIBUTE.search(value)
                if attr:
                    bounds = attr.group(1) or ""
                    value = ATTRIBUTE.sub("", value).strip()
                    min_match = re.search(r"Min\s*=\s*(?:\(\w+\)\()?(-?\d+)", bounds)
                    max_match = re.search(r"Max\s*=\s*(?:\(\w+\)\()?(-?\d+)", bounds)
                    minimum = int(min_match[1]) if min_match else None
                    maximum = int(max_match[1]) if max_match else None
                    immediates.append((index, minimum, maximum))
                parameters.append(value.rsplit(None, 1)[0])
            acle = next((found.groups() for doc in docs if (found := CTYPE.search(doc))), None)
            key = "_".join(["AdvSimd", *(["Arm64"] if arm64 else []), name, *(shape(arg)[0] for arg in parameters)])
            yield Method(key, name, result, parameters, acle, immediates)
        docs.clear()


def vector_info(managed):
    token, ctype, lanes = shape(managed)
    if token.startswith("T"):
        size = int(token[1])
        token = token[2:]
    else:
        size = 1
    _, width, element = re.fullmatch(r"(V)(64|128)(\w+)", token).groups()
    _, _, _, suffix = next(entry for entry in ELEMENTS.values() if entry[0] == element)
    return ctype, lanes, size, "q" if width == "128" else "", suffix


def describe_tuple(method):
    name = method.name
    arg_types = [shape(arg)[1] for arg in method.parameters]
    if method.result.startswith("("):
        ty, _, count, q, suffix = vector_info(method.result)
        if "AndReplicate" in name:
            return ty, f"vld{count}{q}_dup_{suffix}", arg_types, [0]
        if "AndUnzip" in name:
            return ty, f"vld{count}{q}_{suffix}", arg_types, [0]
        return ty, f"vld1{q}_{suffix}_x{count}", arg_types, [0]
    ty, _, count, q, suffix = vector_info(method.parameters[1])
    if name == "StoreVectorAndZip":
        return "void", f"vst{count}{q}_{suffix}", arg_types, [0, 1]
    return "void", f"vst1{q}_{suffix}_x{count}", arg_types, [0, 1]


def describe_acle(method):
    if not method.acle:
        return describe_tuple(method)
    result, name, parameters = method.acle
    c_types = []
    for parameter in split_parameters(parameters):
        parameter = parameter.replace("const ", "").strip()
        if parameter.startswith("__builtin_constant_p"):
            c_types.append("int")
        else:
            c_types.append(re.sub(r"\s", "", re.sub(r"\w+$", "", parameter)))
    order = list(range(len(method.parameters)))
    if method.name.startswith("VectorTableLookup"):
        extension = method.name.endswith("Extension")
        result, _, _, q, suffix = vector_info(method.result)
        table, _, count, _, _ = vector_info(method.parameters[int(extension)])
        name = f"vqtb{'x' if extension else 'l'}{count}{q}_{suffix}"
        c_types = [*([result] if extension else []), table, result.replace("int8", "uint8") if suffix == "s8" else result]
    return result, name, c_types, order


def read_arg(ctype, arg_type, index, values):
    if index in values:
        return str(values[index])
    if ctype == arg_type:
        return f"a{index}"
    if re.fullmatch(r"\w+x\d+x[234]_t", ctype):
        return f"__builtin_bit_cast({ctype}, a{index})"
    if "x" in arg_type and "x" not in ctype:
        return f"({ctype})a{index}[0]"
    return f"({ctype})a{index}"


def acle_expression(method, values):
    c_result, acle, c_args, order = describe_acle(method)
    managed_result, result_lanes = shape(method.result)[1:]
    implicit_lane = len(c_args) == len(order) + 1 and c_args[-1] == "int" and not values
    if len(c_args) != len(order) and not implicit_lane:
        raise ValueError(f"{acle} expects {len(c_args)} parameters but {method.key} has {len(order)}")
    args = [read_arg(ctype, shape(method.parameters[index])[1], index, values)
            for ctype, index in zip(c_args, order)]
    if implicit_lane:
        args.append("0")
    expression = f"{acle}({', '.join(args)})"
    if c_result != managed_result:
        scalar = "x" not in c_result
        if result_lanes and scalar and "Compare" in method.name and managed_result == "float32x2_t":
            # Comparisons return an integer mask. Preserve the bits in the floating result.
            expression = f"(float32x2_t)(uint32x2_t){{{expression}}}"
        elif result_lanes and scalar:
            expression = f"({managed_result}){{{expression}}}"
        else:
            expression = f"({managed_result}){expression}"
    return expression


def pair_body(method):
    name = method.name
    non_temporal = "NonTemporal" in name
    scalar = "Scalar" in name
    if name.startswith("Load"):
        result = shape(method.result)[1]
        item = shape(method.parameters[0])[1][:-1] if scalar else result.rsplit("x", 1)[0] + "_t"
        body = [f"{result} value;"]
        for index in range(2):
            address = f"((unaligned_{item}*)a0 + {index})"
            load = f"__builtin_nontemporal_load({address})" if non_temporal else f"*{address}"
            if scalar:
                vector = result.rsplit("x", 1)[0] + "_t"
                load = f"({vector}){{{load}}}"
            body.append(f"value.val[{index}] = {load};")
        return body + [f"*(unaligned_{result}*)out = value;"]
    item = shape(method.parameters[0])[1][:-1] if scalar else shape(method.parameters[1])[1]
    from_tuple = len(method.parameters) == 2
    body = []
    for index in range(2):
        address = f"((unaligned_{item}*)a0 + {index})"
        value = f"a1.val[{index}]" if from_tuple else f"a{index + 1}"
        if scalar:
            value += "[0]"
        body.append(f"__builtin_nontemporal_store({value}, {address});" if non_temporal else f"*{address} = {value};")
    return body


def shift_body(method, result):
    name = method.name.removesuffix("Scalar")
    _, lanes, _, _, suffix = vector_info(method.result)
    bits = suffix[1:]
    signed = name == "ShiftRightArithmetic"
    element = f"{'int' if signed else 'uint'}{bits}_t"
    vector = f"{element[:-2]}x{lanes}_t"
    if name == "ShiftLeftLogical":
        expression = f"({vector})a0 << ({element})a1"
    elif name in {"ShiftRightArithmetic", "ShiftRightLogical"}:
        # A count equal to the element width is allowed by the API.
        expression = f"(({vector})a0 >> ({element})(a1 - 1)) >> ({element})1"
    elif name == "ShiftLeftAndInsert":
        shift = f"({element})a2"
        expression = f"(({vector})a1 << {shift}) | (({vector})a0 & ~(~(({vector}){{0}}) << {shift}))"
    else:
        assert name == "ShiftRightAndInsert"
        shift = f"({element})(a2 - 1)"
        expression = (f"((({vector})a1 >> {shift}) >> ({element})1) | "
                      f"(({vector})a0 & ~((~(({vector}){{0}}) >> {shift}) >> ({element})1))")
    return [f"*(unaligned_{result}*)out = ({result})({expression});"]


def fused_subtract(method, result):
    # FMLS negates the first multiplicand. LLVM can commute the operands
    # of fma(-x, y, z), changing which NaN gets its sign flipped.
    lanes = shape(method.result)[2]
    kind = "s" if result.startswith("float32") else "d"
    reg = f"%{kind}" if "Scalar" in method.name.split("By")[0] else "%"
    suffix = "" if reg != "%" else f".{lanes}{kind}"
    if reg != "%" and "By" not in method.name:
        opcode = {"FusedMultiplySubtractScalar": "fmsub", "FusedMultiplyAddNegatedScalar": "fnmadd",
                  "FusedMultiplySubtractNegatedScalar": "fnmsub"}[method.name]
        asm = f"{opcode} {reg}0, {reg}1, {reg}2, {reg}0"
    else:
        rhs = f"%2{suffix}" if "By" not in method.name else f"%2.{kind}[LANE]"
        asm = f"fmls {reg}0{suffix}, {reg}1{suffix}, {rhs}"
    statement = f'__asm__("{asm}" : "+w"(a0) : "w"(a1), "w"(a2));'
    body = []
    if method.immediates:
        [(index, minimum, maximum)] = method.immediates
        body.append(f"switch (a{index}) {{")
        for lane in range(minimum or 0, maximum + 1):
            body.append(f"case {lane}: {statement.replace('LANE', str(lane))} break;")
        body.append("default: __builtin_unreachable(); }")
    else:
        body.append(statement.replace("LANE", "0"))
    return body + [f"*(unaligned_{result}*)out = a0;"]


def method_body(method):
    name = method.name
    result = shape(method.result)[1]
    if name == "MinAcross" and result == "int32x2_t":
        return ["*(unaligned_int32x2_t*)out = (int32x2_t){vminvq_s32(a0)};"]
    if name.startswith("FusedMultiplySubtract") or name == "FusedMultiplyAddNegatedScalar":
        return fused_subtract(method, result)
    if name.startswith(("LoadPair", "StorePair")):
        return pair_body(method)
    if name == "InsertSelectedScalar":
        return ["a0[a1] = a2[a3];", f"*(unaligned_{result}*)out = a0;"]
    if name == "Extract" and len(method.parameters) == 2:
        return [f"*(unaligned_{result}*)out = a0[a1];"]
    if name == "Insert":
        return ["a0[a1] = a2;", f"*(unaligned_{result}*)out = a0;"]
    if name == "InsertScalar":
        return ["a0[a1] = a2[0];", f"*(unaligned_{result}*)out = a0;"]
    if method.immediates and name.removesuffix("Scalar") in {
        "ShiftLeftLogical", "ShiftRightLogical", "ShiftRightArithmetic", "ShiftLeftAndInsert", "ShiftRightAndInsert",
    }:
        return shift_body(method, result)
    if name.startswith("DuplicateSelectedScalar"):
        lanes = shape(method.result)[2]
        expression = ", ".join(["a0[a1]"] * lanes)
        return [f"*(unaligned_{result}*)out = ({result}){{{expression}}};"]
    if name == "LoadAndInsertScalar":
        _, _, count, _, _ = vector_info(method.result)
        item = shape(method.parameters[2])[1][:-1]
        return [*(f"a0{f'.val[{i}]' if count > 1 else ''}[a1] = ((unaligned_{item}*)a2)[{i}];" for i in range(count)),
                f"*(unaligned_{result}*)out = a0;"]
    if name == "StoreSelectedScalar":
        value, _, count, _, _ = vector_info(method.parameters[1])
        item = shape(method.parameters[0])[1][:-1]
        return [f"((unaligned_{item}*)a0)[{i}] = a1{f'.val[{i}]' if count > 1 else ''}[a2];" for i in range(count)]
    bitwise = {
        "And": "a & b",
        "Or": "a | b",
        "Xor": "a ^ b",
        "Not": "~a",
        "OrNot": "a | ~b",
        "BitwiseClear": "a & ~b",
        "CompareTest": "(a & b) != 0",
        "CompareTestScalar": "(a & b) != 0",
    }
    if name in bitwise:
        # All these operations use the bits independently of the managed element type.
        _, lanes, _, _, suffix = vector_info(method.result)
        bits = suffix[1:]
        ty = f"uint{bits}x{lanes}_t"
        body = [f"{ty} {letter} = ({ty})a{i};" for i, letter in enumerate("ab"[:len(method.parameters)])]
        return body + [f"*(unaligned_{result}*)out = ({result})({bitwise[name]});"]
    scalar_single = {
        "AbsScalar": "__builtin_fabsf(a0[0])",
        "AddScalar": "a0[0] + a1[0]",
        "SubtractScalar": "a0[0] - a1[0]",
        "MultiplyScalar": "a0[0] * a1[0]",
        "DivideScalar": "a0[0] / a1[0]",
        "NegateScalar": "-a0[0]",
        "SqrtScalar": "__builtin_sqrtf(a0[0])",
        "CeilingScalar": "__builtin_ceilf(a0[0])",
        "FloorScalar": "__builtin_floorf(a0[0])",
        "RoundToPositiveInfinityScalar": "__builtin_ceilf(a0[0])",
        "RoundToNegativeInfinityScalar": "__builtin_floorf(a0[0])",
        "RoundToZeroScalar": "__builtin_truncf(a0[0])",
        "RoundAwayFromZeroScalar": "__builtin_roundf(a0[0])",
        "MaxScalar": "vmax_f32(a0, a1)[0]",
        "MinScalar": "vmin_f32(a0, a1)[0]",
        "MaxNumberScalar": "vmaxnm_f32(a0, a1)[0]",
        "MinNumberScalar": "vminnm_f32(a0, a1)[0]",
        "FusedMultiplyAddScalar": "__builtin_fmaf(a1[0], a2[0], a0[0])",
    }
    if result == "float32x2_t" and name in scalar_single:
        return [f"*(unaligned_{result}*)out = ({result}){{{scalar_single[name]}}};"]
    if method.immediates:
        [(index, minimum, maximum)] = method.immediates
        assert maximum is not None, method
        body = [f"switch (a{index}) {{"]
        for value in range(minimum or 0, maximum + 1):
            expression = acle_expression(method, {index: value})
            statement = expression if result == "void" else f"*(unaligned_{result}*)out = {expression}"
            body.append(f"case {value}: {statement}; return;")
        return body + ["default: __builtin_unreachable();", "}"]
    expression = acle_expression(method, {})
    return [expression + ";" if result == "void" else f"*(unaligned_{result}*)out = {expression};"]


def source(methods):
    types = {shape(ty)[1] for method in methods for ty in [method.result, *method.parameters]}
    for ty in list(types):
        if re.search(r"x[234]_t$", ty) and ty.count("x") == 2:
            types.add(ty.rsplit("x", 1)[0] + "_t")
    types.update(entry[1] + "_t" for entry in ELEMENTS.values())
    lines = ["#include <arm_neon.h>"]
    for ty in sorted(types - {"void"}):
        lines.append(f"typedef {ty} unaligned_{ty.replace('*', '_ptr')} __attribute__((aligned(1), may_alias));")
    for index, method in enumerate(methods):
        params = ", ".join(["void* out", *(f"void* in{i}" for i in range(len(method.parameters)))])
        lines += [f'#line 1 "{method.key}"', f"void emit{index}({params}) {{"]
        for i, param in enumerate(method.parameters):
            ty = shape(param)[1]
            lines.append(f"{ty} a{i} = *(unaligned_{ty.replace('*', '_ptr')}*)in{i};")
        try:
            lines.extend(method_body(method))
        except Exception as error:
            raise ValueError(method) from error
        lines.append("}")
    return "\n".join(lines)


def bounds_source(entries):
    groups = defaultdict(list)
    for method in entries:
        for index, minimum, maximum in method.immediates:
            assert method.parameters[index] == "byte" and maximum is not None, method
            groups[(index, minimum or 0, maximum)].append(method.key)
    lines = [
        "// Licensed to the .NET Foundation under one or more agreements.",
        "// The .NET Foundation licenses this file to you under the MIT license.",
        "",
        "// To regenerate this file, run eng/pipelines/runtimelab/generate-llvm-advsimd.py.",
        "",
        "namespace ILCompiler",
        "{",
        "    public sealed partial class LlvmIntrinsicILProvider",
        "    {",
        "        internal static (int min, int max) AdvSimdBounds(string op, int arg) => (op, arg) switch",
        "        {",
    ]
    for (index, minimum, maximum), names in sorted(groups.items()):
        lines += [f'            ("{name}", {index}) or' for name in sorted(names)[:-1]]
        lines.append(f'            ("{sorted(names)[-1]}", {index}) => ({minimum}, {maximum}),')
    return "\n".join(lines + ["            _ => (0, 255),", "        };", "    }", "}", ""])


def recipe_source(entries, ir):
    decls = {}
    for line in ir.splitlines():
        if line.startswith("declare "):
            name = re.search(r"@(\w[\w.]*)\(", line)[1]
            assert name.startswith("llvm."), f"Unexpected external call to {name}"
            decls[name] = re.sub(r" #\d+$", "", line)
    functions = dict(re.findall(r"^define [^\n]* @emit(\d+)\([^\n]*\{\n(.*?)^}", ir, re.M | re.S))
    assert len(functions) == len(entries), (len(functions), len(entries))
    bodies = {}
    lookup = []
    for index, method in enumerate(entries):
        body = functions[str(index)]
        body = re.sub(r" +;.*$", "", body, flags=re.M)
        body = re.sub(r", !tbaa !\d+", "", body)
        body = body.replace("tail call ", "call ")
        body = re.sub(r" #\d+, !srcloc !\d+", "", body)
        metadata = ""
        if "!nontemporal" in body:
            body = re.sub(r"!nontemporal !\d+", "!nontemporal !0", body)
            metadata = "!0 = !{i32 1}\n"
        count = len(method.parameters) + 1
        signature = ", ".join(f"ptr %{i}" for i in range(count))
        recipe = f"define void @recipe({signature}) {{\n{body}}}\n"
        declarations = sorted(set(re.findall(r"@(llvm\.[\w.]+)\(", body)))
        recipe += "".join(decls[name] + "\n" for name in declarations) + metadata
        assert len(recipe) < 16000, (method.key, len(recipe))
        recipe_id = bodies.setdefault(recipe, len(bodies))
        lookup.append((method.key, recipe_id))
    assert len({name for name, _ in lookup}) == len(lookup), "Duplicate signature"
    lines = [
        "// Licensed to the .NET Foundation under one or more agreements.",
        "// The .NET Foundation licenses this file to you under the MIT license.",
        "",
        "// LLVM IR recipes for AdvSimd. Regenerate with eng/pipelines/runtimelab/generate-llvm-advsimd.py.",
        "",
        "static const char* const AdvSimdRecipes[] = {",
    ]
    lines.extend(f'R"ir({body})ir",' for body in bodies)
    lines += ["};", "", "static const AdvSimdRecipeEntry AdvSimdRecipeEntries[] = {"]
    lines.extend(f'    {{"{name}", {index}}},' for name, index in sorted(lookup))
    return "\n".join(lines + ["};", ""])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--clang", default="clang", help="Path to Clang 22")
    parser.add_argument("--c-source", type=Path, help="Write the intermediate ACLE source")
    parser.add_argument("--bounds-only", action="store_true", help="Regenerate only the managed immediate bounds")
    args = parser.parse_args()
    entries = list(methods())
    if args.bounds_only:
        BOUNDS.write_text(bounds_source(entries))
        return
    result = source(entries)
    if args.c_source:
        args.c_source.write_text(result)
    else:
        clang = subprocess.run(
            [args.clang, "-target", "aarch64-none-elf", "-ffreestanding", "-fno-math-errno", "-fwrapv", "-O1",
             "-Wno-pointer-sign", "-S", "-emit-llvm", "-x", "c", "-", "-o", "-"],
            input=result, text=True, check=True, stdout=subprocess.PIPE,
        )
        (JIT / "llvmadvsimdrecipes.inl").write_text(recipe_source(entries, clang.stdout))
        BOUNDS.write_text(bounds_source(entries))


if __name__ == "__main__":
    main()
