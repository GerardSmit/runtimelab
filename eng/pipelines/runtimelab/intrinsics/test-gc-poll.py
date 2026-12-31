#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Check that a small loop bounded by a byte and a loop over an enumerator need no GC poll, a loop bounded by an int does,
an enumerator that goes through several arrays only polls between them, and a loop around a bounded loop
does not make that one poll. Also check the weights and the alignment of the loops over such an enumerator."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
import tempfile


FIXTURE = """
using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

unsafe class PollCheck
{
    static int Main() { byte* p = stackalloc byte[512]; Bounded(p); Unbounded(p, Environment.TickCount); return p[320] + Foreach(new Items(new int[] { 1 })) + ForeachRow(new Rows(new int[2][])) + Nested(new int[9], p[1]) + ForeachFiltered(new Filtered(new int[2][], new int[2][])) + ForeachPaths(new Rows(new int[2][]), new int[2]); }

    // At most 255 iterations of a leaf body: the trap flag probe is redundant.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Bounded(byte* p)
    {
        var x = Unsafe.ReadUnaligned<Vector128<byte>>(p);
        for (int i = 0; i < p[128]; i++)
            x = Sse2.Max(x, Unsafe.ReadUnaligned<Vector128<byte>>(p + 144 + i * 16));
        Unsafe.WriteUnaligned(p + 320, x);
    }

    // The same loop with an int bound can run for a long time and must stay interruptible.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Unbounded(byte* p, int n)
    {
        var x = Unsafe.ReadUnaligned<Vector128<byte>>(p);
        for (int i = 0; i < n; i++)
            x = Sse2.Max(x, Unsafe.ReadUnaligned<Vector128<byte>>(p + 144 + (i & 7) * 16));
        Unsafe.WriteUnaligned(p + 320, x);
    }

    // Like the enumerator of a list, with a separate path for the end.
    struct Items
    {
        readonly int[] _items;
        int _index;

        public Items(int[] items) { _items = items; _index = 0; Current = 0; }
        public Items GetEnumerator() => this;
        public int Current { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if ((uint)_index < (uint)_items.Length)
            {
                Current = _items[_index];
                _index++;
                return true;
            }

            _index = -1;
            return false;
        }
    }

    // The index goes up to the length of the array. A poll would keep LLVM from vectorizing the loop.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Foreach(Items items)
    {
        int sum = 0;
        foreach (int value in items)
            sum += value;
        return sum;
    }

    // Like the rows of a query, which are in several arrays. Some of them can be empty.
    ref struct Rows
    {
        readonly int[][] _chunks;
        int _chunk, _row, _count;
        ref int _current;

        public Rows(int[][] chunks) => _chunks = chunks;
        public readonly Rows GetEnumerator() => this;
        public readonly int Current => _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (++_row < _count)
            {
                _current = ref Unsafe.Add(ref _current, 1);
                return true;
            }
            while (_chunk < _chunks.Length)
            {
                int[] chunk = _chunks[_chunk++];
                if (chunk.Length != 0)
                {
                    _current = ref chunk[0];
                    _row = 0;
                    _count = chunk.Length;
                    return true;
                }
            }
            return false;
        }
    }

    // The rows of one array end by themselves, so only the way to the next array needs a poll.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ForeachRow(Rows rows)
    {
        int product = 1;
        foreach (int value in rows)
            product *= value;
        return product;
    }

    // The filter has a counter of its own, for the rows of its own arrays. It starts again with every array of rows.
    ref struct Filtered
    {
        readonly int[][] _chunks, _marks;
        int _chunk, _row, _count, _array, _index, _length;
        ref int _current, _mark;

        public Filtered(int[][] chunks, int[][] marks) { _chunks = chunks; _marks = marks; }
        public readonly Filtered GetEnumerator() => this;
        public readonly int Current => _current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            while (true)
            {
                if (++_row < _count)
                {
                    _current = ref Unsafe.Add(ref _current, 1);
                }
                else
                {
                    int[] chunk;
                    do
                    {
                        if (_chunk >= _chunks.Length)
                            return false;
                        chunk = _chunks[_chunk++];
                    }
                    while (chunk.Length == 0);
                    _current = ref chunk[0];
                    _row = 0;
                    _count = chunk.Length;
                    _index = -1;
                    _length = -1;
                }
                if (++_index < _length)
                {
                    _mark = ref Unsafe.Add(ref _mark, 1);
                }
                else
                {
                    int[] marks = _marks[_array++];
                    _mark = ref marks[0];
                    _index = 0;
                    _length = marks.Length;
                }
                if (_mark != 0)
                    return true;
            }
        }
    }

    // Both counters nearly always go on with the next row.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ForeachFiltered(Filtered rows)
    {
        int product = 1;
        foreach (int value in rows)
            product *= value;
        return product;
    }

    // Most of the work for a row is on one of two paths.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ForeachPaths(Rows rows, int[] totals)
    {
        ref int total = ref totals[0];
        foreach (int value in rows)
        {
            if ((value & 1) != 0)
            {
                total = (total ^ value) * 31 + (total >> 3);
                Unsafe.Add(ref total, 1) += value * 7 ^ total;
            }
            else
            {
                Unsafe.Add(ref total, 2) = (Unsafe.Add(ref total, 2) - value) * 13 ^ (total << 2);
                Unsafe.Add(ref total, 3) ^= value + total * 5;
            }
        }
        return total;
    }

    // Only the outer loop may poll. The inner loop is skipped if the array is empty, so not every iteration gets to it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Nested(int[] values, int count)
    {
        int result = 0;
        for (int i = 0; i < count; i++)
        {
            int sum = 0;
            for (int j = 0; j < values.Length; j++)
                sum += values[j];
            result = result * 31 + sum;
        }
        return result;
    }
}
"""


def body(ir, name):
    match = re.search(rf"^define [^\n]*PollCheck_PollCheck__{name}\b[^\n]*\{{\n(.*?)^\}}", ir, re.MULTILINE | re.DOTALL)
    if not match:
        raise RuntimeError(f"{name} is missing from the LLVM output")
    return match.group(1)


def metadata(ir, text, kind):
    """The definitions of the metadata of a kind that is attached to the instructions in the text."""
    return [re.search(rf"^!{number} = (.*)$", ir, re.MULTILINE).group(1)
            for number in re.findall(rf"{kind} !(\d+)", text)]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ilc", required=True, type=Path)
    parser.add_argument("--corelib", required=True, type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--clang", default="clang")
    parser.add_argument("--dump", type=Path, help="write the LLVM IR here")
    args = parser.parse_args()
    ilc = [str(args.ilc.resolve())]
    if args.ilc.suffix == ".dll":
        ilc.insert(0, args.dotnet)
    sdk = subprocess.check_output([args.dotnet, "--list-sdks"], text=True).splitlines()[-1]
    version, location = sdk.split(" [")
    csc = Path(location.rstrip("]")) / version / "Roslyn/bincore/csc.dll"
    with tempfile.TemporaryDirectory() as temp:
        directory = Path(temp)
        corelib = directory / "System.Private.CoreLib.dll"
        shutil.copyfile(args.corelib, corelib)
        (directory / "PollCheck.cs").write_text(FIXTURE)
        subprocess.run([args.dotnet, str(csc), "/nologo", "/nostdlib", "/optimize", "/unsafe", f"/r:{corelib}",
                        "/out:PollCheck.exe", "PollCheck.cs"], cwd=temp, check=True)
        subprocess.run([*ilc, "PollCheck.exe", "-r", str(corelib), "--targetos:windows", "--targetarch:x64",
                        "--codegen:llvm", "--codegenopt:MaxLlvmModuleCount=1", "-O", "--reflectiondata:none",
                        "--instruction-set:x86-64-v3", "-o", "output.o"], cwd=temp, check=True)
        ir = ""
        for module in sorted(directory.glob("output.*.bc")):
            subprocess.run([args.clang, "--target=x86_64-pc-windows-msvc", "-Wno-override-module", "-S", "-emit-llvm",
                            module.name, "-o", "output.ll"], cwd=temp, check=True)
            ir += (directory / "output.ll").read_text(encoding="utf-8")
        if args.dump:
            args.dump.write_text(ir, encoding="utf-8")
        bounded = body(ir, "Bounded")
        unbounded = body(ir, "Unbounded")
        if "RhpGcPoll" in bounded or "RhpTrapThreads" in bounded:
            raise RuntimeError("The loop bounded by a byte still polls for GC suspension:\n" + bounded)
        foreach = body(ir, "Foreach")
        if "RhpGcPoll" in foreach or "RhpTrapThreads" in foreach:
            raise RuntimeError("The loop over an enumerator polls for GC suspension:\n" + foreach)
        rows = body(ir, "ForeachRow")
        blocks = re.split(r"\n(?=[\w.$-]+:)", rows)
        row = next(block for block in blocks if " mul " in block)
        header = re.search(r"br label %([\w.$-]+)", row)
        header = next((block for block in blocks if header and block.startswith(header.group(1) + ":")), "")
        if rows.count("load volatile i32, ptr @RhpTrapThreads") != 1 or "RhpTrapThreads" in row + header or not header:
            raise RuntimeError("The enumerator does not only poll between two arrays:\n" + rows)
        nested = body(ir, "Nested")
        inner = [block for block in re.split(r"\n(?=[\w.$-]+:)", nested)
                 if re.search(rf"^  br .*label %{re.escape(block.split(':')[0])}\b", block, re.MULTILINE)]
        if nested.count("load volatile i32, ptr @RhpTrapThreads") != 1 or len(inner) != 1 or "RhpTrapThreads" in inner[0]:
            raise RuntimeError("Not only the outer loop polls:\n" + nested)
        for name, count in ("ForeachRow", 1), ("ForeachFiltered", 2):
            weights = [weight for weight in metadata(ir, body(ir, name), "!prof") if "i32 1, i32 4096" in weight]
            if len(weights) != count:
                raise RuntimeError(f"{len(weights)} instead of {count} tests go on with the next row:\n" + body(ir, name))
        # The short loop that looks for the next array starts at a line as well.
        for name, count in ("ForeachRow", 1), ("ForeachPaths", 2):
            loops = {loop for loop in metadata(ir, body(ir, name), "!llvm.loop")
                     if any('"llvm.loop.align", i32 64' in size for size in metadata(ir, loop, ","))}
            if len(loops) != count:
                raise RuntimeError(f"{len(loops)} instead of {count} loops start at a line:\n" + body(ir, name))
        if "RhpGcPoll" not in unbounded or "RhpTrapThreads" not in unbounded:
            raise RuntimeError("The loop bounded by an int lost its GC poll:\n" + unbounded)
    print("Verified the GC poll of bounded and unbounded loops")


if __name__ == "__main__":
    main()
