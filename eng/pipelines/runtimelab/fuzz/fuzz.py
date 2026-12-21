#!/usr/bin/env python3
"""Differential fuzzing of NativeAOT-LLVM on a native target against NativeAOT (RyuJIT) and CoreCLR.

Generates random C# programs with the Fuzzlyn generator (https://github.com/jakobbotsch/Fuzzlyn, built
separately; pass its executable with --fuzzlyn), compiles a batch of them into one executable per
variant, runs each and compares a checksum of every value the programs compute, per program.

Variants:
  jit          CoreCLR with its JIT (dotnet build, no publish): tells whether NativeAOT itself is right
  ryujit       NativeAOT with RyuJIT, the SDK's own compiler packages: the reference
  ryujit-debug NativeAOT with RyuJIT, Debug: built on demand to check a Debug variant that differs
  llvm         NativeAOT-LLVM, Release
  llvm-debug   NativeAOT-LLVM, Debug (unoptimized code)
  llvm-size    NativeAOT-LLVM, Release with OptimizationPreference=Size
  llvm-emulated NativeAOT-LLVM, Release with the emulated exception handling model

The LLVM variants consume the packages of this repository's build (artifacts/packages/<config>/Shipping),
the same way a user's project does (see test-packages.ps1).

Examples:
  python fuzz.py --fuzzlyn D:/tools/fuzzlyn/Fuzzlyn.exe --batches 10 --batch-size 25
  python fuzz.py --fuzzlyn ... --seeds "123-vector128,vectort 456"   # rerun specific programs
  python fuzz.py --fuzzlyn ... --seeds 123 --sites            # print every checksum site
  python fuzz.py --fuzzlyn ... --llvm-props=-p:IlcToolsPath=<ilc-published dir>/   # test a locally built compiler
  python fuzz.py --fuzzlyn ... --rid win-x86 --jobs 4 --batches 100 --batch-size 50   # a long 32-bit campaign

--rid win-x86 needs the x86 packages of this repository (build.cmd ... nativeaot.packages -a x86
/p:NativeAotLlvm=true); there is no CoreCLR variant for a RID the host .NET can't run. --jobs builds and
runs that many batches at the same time.

Mismatches are saved under <work>/mismatches/<batch>/ with the sources and every variant's output.
Every batch appends its counts to <work>/summary.jsonl, so long campaigns can be totalled.
The exit code is 1 when a variant disagreed with the reference.
"""

import argparse
import concurrent.futures
import glob
import json
import os
import platform
import random
import re
import shutil
import subprocess
import sys
import threading
import time

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
REPO_ROOT = os.path.abspath(os.path.join(SCRIPT_DIR, "..", "..", "..", ".."))
IS_WINDOWS = os.name == "nt"
EXE = ".exe" if IS_WINDOWS else ""

VARIANTS = {
    "jit": {"codegen": "jit", "config": "Release", "props": []},
    "ryujit": {"codegen": "ryujit", "config": "Release", "props": []},
    "ryujit-debug": {"codegen": "ryujit", "config": "Debug", "props": []},
    "llvm":{"codegen": "llvm", "config": "Release", "props": []},
    "llvm-debug": {"codegen": "llvm", "config": "Debug", "props": []},
    "llvm-size": {"codegen": "llvm", "config": "Release", "props": ["-p:OptimizationPreference=Size"]},
    "llvm-emulated": {"codegen": "llvm", "config": "Release", "props": ["-p:IlcLlvmExceptionHandlingModel=emulated"]},
}

PNSE = " System.PlatformNotSupportedException"

# The extension sets programs are generated with. Each program gets one of them at random.
EXTENSION_SETS = ["", "vector128", "vectort", "vector128,vectort", "vector128,vector256,vectort"]


def log(message):
    print(message, flush=True)


def find_package_version(packages):
    for path in glob.glob(os.path.join(packages, "Microsoft.DotNet.ILCompiler.LLVM.*.nupkg")):
        name = os.path.basename(path)
        if not name.endswith(".symbols.nupkg"):
            return name[len("Microsoft.DotNet.ILCompiler.LLVM."):-len(".nupkg")]
    sys.exit(f"Microsoft.DotNet.ILCompiler.LLVM package not found in '{packages}'")


def setup_work_dir(work, packages):
    os.makedirs(work, exist_ok=True)
    # Keep the repository's MSBuild files and package settings out of the projects.
    for name in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
        with open(os.path.join(work, name), "w") as f:
            f.write("<Project />\n")
    with open(os.path.join(work, "NuGet.config"), "w") as f:
        f.write(f"""<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local-nativeaot-llvm" value="{packages}" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
""")


def generate(fuzzlyn, seed_spec):
    # Fuzzlyn targets an older .NET; let it run on the repository's own.
    env = dict(os.environ)
    env.setdefault("DOTNET_ROOT", os.path.join(REPO_ROOT, ".dotnet"))
    env.setdefault("DOTNET_ROLL_FORWARD", "Major")
    result = subprocess.run([fuzzlyn, "--seed", seed_spec, "--output-source", "--checksum"],
                            capture_output=True, text=True, encoding="utf-8", env=env)
    if result.returncode != 0 or "// Seed:" not in result.stdout:
        raise RuntimeError(f"Fuzzlyn failed for {seed_spec}: {result.stdout[-2000:]}{result.stderr[-2000:]}")
    return result.stdout


def to_namespace(source, name):
    """Moves a generated program into a namespace of its own, so that a batch compiles into one assembly."""
    usings, body = [], []
    for line in source.splitlines():
        if not body and (line.startswith("using ") or line.startswith("//") or not line.strip()):
            if line.startswith("using "):
                usings.append(line)
            continue
        body.append(line)
    return "\n".join(usings) + f"\nnamespace {name}\n{{\n" + "\n".join(body) + "\n}\n"


def program_name(seed_spec):
    return "P" + re.sub(r"[^0-9A-Za-z]", "_", seed_spec)


def write_batch(src_dir, programs):
    if os.path.exists(src_dir):
        shutil.rmtree(src_dir)
    os.makedirs(src_dir)
    shutil.copy(os.path.join(SCRIPT_DIR, "Driver.cs"), src_dir)
    entries = []
    for seed_spec, source in programs:
        name = program_name(seed_spec)
        with open(os.path.join(src_dir, name + ".cs"), "w", encoding="utf-8") as f:
            f.write(to_namespace(source, name))
        entries.append(f'        ("{seed_spec}", global::{name}.Program.Main),')
    with open(os.path.join(src_dir, "FuzzPrograms.cs"), "w", encoding="utf-8") as f:
        f.write("public static class FuzzPrograms\n{\n"
                "    public static readonly (string, System.Action<Fuzzlyn.ExecutionServer.IRuntime>)[] All =\n    {\n"
                + "\n".join(entries) + "\n    };\n}\n")


class Builder:
    def __init__(self, args, package_version):
        self.args = args
        self.package_version = package_version
        self.dotnet = os.path.join(REPO_ROOT, ".dotnet", "dotnet" + EXE)
        self.env = dict(os.environ)
        self.env["DOTNET_ROOT"] = os.path.join(REPO_ROOT, ".dotnet")
        self.env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        self.env["DOTNET_NOLOGO"] = "1"
        self.env["MSBUILDDISABLENODEREUSE"] = "1"
        self.env["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1"
        # Every development build has the same version: a shared package cache would serve stale packages.
        self.env["NUGET_PACKAGES"] = os.path.join(args.work, "packages")
        # NativeAOT compiles for the x86-64-v2 baseline by default. The JIT would use the machine's AVX,
        # and with that another size of Vector<T> and other results for the programs that use it.
        if not args.rid.endswith("arm64"):
            self.env["DOTNET_EnableAVX"] = "0"
        self.restored = set()
        # The first restore of each variant fills the shared package cache; later ones only read it.
        self.restore_lock = threading.Lock()

    def project_dir(self, variant, slot):
        return os.path.join(self.args.work, "variants", f"{variant}-{slot}" if slot else variant)

    def build(self, variant, src_dir, slot=0):
        spec = VARIANTS[variant]
        project_dir = self.project_dir(variant, slot)
        os.makedirs(project_dir, exist_ok=True)
        shutil.copy(os.path.join(SCRIPT_DIR, "Fuzz.csproj"), project_dir)
        out_dir = os.path.join(project_dir, "out")
        if os.path.exists(out_dir):
            shutil.rmtree(out_dir)
        command = [self.dotnet, "build" if spec["codegen"] == "jit" else "publish", "Fuzz.csproj",
                   "-c", spec["config"], "-o", out_dir, "-nologo", "-clp:ErrorsOnly",
                   f"-p:Codegen={spec['codegen']}", f"-p:FuzzSourceDir={src_dir}",
                   f"-p:IlcLlvmPackageVersion={self.package_version}"] + spec["props"]
        if spec["codegen"] == "llvm":
            command += self.args.llvm_props.split()
        if spec["codegen"] != "jit":
            command += ["-r", self.args.rid]
        if (variant, slot) in self.restored:
            command.append("--no-restore")
        start = time.time()
        first_restore = not any(v == variant for v, _ in self.restored)
        if first_restore:
            self.restore_lock.acquire()
        try:
            result = subprocess.run(command, cwd=project_dir, env=self.env, capture_output=True, text=True,
                                    encoding="utf-8", errors="replace")
        finally:
            if first_restore:
                self.restore_lock.release()
        elapsed = time.time() - start
        if result.returncode != 0:
            return None, elapsed, result.stdout[-6000:] + result.stderr[-2000:]
        self.restored.add((variant, slot))
        if spec["codegen"] == "jit":
            return [self.dotnet, os.path.join(out_dir, "Fuzz.dll")], elapsed, ""
        return [os.path.join(out_dir, "Fuzz" + EXE)], elapsed, ""

    def run(self, command, count, extra=()):
        """Runs the programs from the first to the last, past crashes. Returns {index: result line}."""
        results, outputs, first = {}, [], 0
        while first < count:
            try:
                result = subprocess.run(command + [str(first)] + list(extra), env=self.env, capture_output=True,
                                        text=True, encoding="utf-8", errors="replace", timeout=self.args.timeout)
                stdout, code = result.stdout, result.returncode
            except subprocess.TimeoutExpired as e:
                stdout = e.stdout.decode("utf-8", "replace") if isinstance(e.stdout, bytes) else (e.stdout or "")
                code = "timeout"
            outputs.append(stdout)
            last = first - 1
            for line in stdout.splitlines():
                parts = line.split(" ", 2)
                if len(parts) == 3 and parts[0].isdigit():
                    last = int(parts[0])
                    results[last] = parts[2]
            if "done" in stdout.splitlines() and code == 100:
                break
            # The program after the last one that finished crashed the process or did not finish.
            results[last + 1] = f"CRASH {code}"
            first = last + 2
        return results, "".join(outputs)


def sites_agree_before_exception(builder, reference_command, variant_command, index):
    """Whether a variant computes every checksum site of a program that the reference reached before it threw."""
    def sites(command):
        try:
            result = subprocess.run(command + [str(index), "--sites", "--only"], env=builder.env, capture_output=True,
                                    text=True, encoding="utf-8", errors="replace", timeout=builder.args.timeout)
        except subprocess.TimeoutExpired:
            return None
        return [line for line in result.stdout.splitlines() if line.startswith("site ")]

    expected, actual = sites(reference_command), sites(variant_command)
    return expected is not None and actual is not None and actual[:len(expected)] == expected


def batch_variants(args, number):
    """The variants of a batch: all of them, or with --rotate the first LLVM variant and the ones before it, and one
    of the others in turn."""
    if not args.rotate:
        return args.variants
    first = next((i for i, v in enumerate(args.variants) if VARIANTS[v]["codegen"] == "llvm"), len(args.variants))
    fixed, others = args.variants[:first + 1], args.variants[first + 1:]
    return fixed + ([others[number % len(others)]] if others else [])


def run_batch(args, builder, batch_name, programs, slot=0, variants=None):
    src_dir = os.path.join(args.work, "batches", batch_name)
    write_batch(src_dir, programs)
    seeds = [seed for seed, _ in programs]
    results, outputs, failures, commands = {}, {}, {}, {}
    variants = variants or args.variants
    for variant in variants:
        command, elapsed, error = builder.build(variant, src_dir, slot)
        if command is None:
            failures[variant] = error
            log(f"  {batch_name} {variant}: build failed after {elapsed:.0f} s")
            continue
        commands[variant] = command
        start = time.time()
        results[variant], outputs[variant] = builder.run(command, len(programs), ["--sites"] if args.sites else [])
        log(f"  {batch_name} {variant}: built in {elapsed:.0f} s, ran in {time.time() - start:.1f} s")

    # The LLVM variants are compared with NativeAOT when it ran: both compile ahead of time, so they share
    # differences from CoreCLR such as which vector APIs are supported. CoreCLR is compared with NativeAOT
    # too, which tells whether NativeAOT itself is right; those differences are reported but not counted.
    # Where NativeAOT differs from CoreCLR, an LLVM variant that gets CoreCLR's result isn't counted either.
    #
    # NativeAOT has no implementation of RuntimeHelpers.InitializeArray: it throws PlatformNotSupportedException
    # unless the JIT's importer recognizes the IL sequence of an array initializer and expands the call. That
    # depends on how the importer saw the evaluation stack, so it differs between Debug and Release IL and
    # between RyuJIT for one architecture and the LLVM JIT. Where the reference throws it and a variant runs
    # on, as CoreCLR would, nothing after the reference's exception can be compared. The variant then only has
    # to agree with the reference on every checksum site before the exception.
    reference = "ryujit" if "ryujit" in results else variants[0]
    coreclr = next((v for v in variants if VARIANTS[v]["codegen"] == "jit" and v in results), None)
    mismatches, oracle = [], []
    if reference in results:
        for variant in variants:
            if variant == reference or variant not in results:
                continue
            for i, seed in enumerate(seeds):
                expected, actual = results[reference].get(i), results[variant].get(i)
                if expected != actual:
                    entry = {"seed": seed, "variant": variant, "expected": expected, "actual": actual}
                    if VARIANTS[variant]["codegen"] == "jit":
                        oracle.append(entry)
                    elif coreclr is not None and reference != coreclr and results[coreclr].get(i) == actual:
                        log(f"  {batch_name} {variant} matches CoreCLR where NativeAOT differs: {seed}")
                    elif (expected or "").endswith(PNSE) and sites_agree_before_exception(builder, commands[reference],
                                                                                         commands[variant], i):
                        log(f"  {batch_name} {variant} agrees with {reference} up to its PlatformNotSupportedException: {seed}")
                    else:
                        mismatches.append(entry)

    # Debug and Release builds of a program can compute different values: the C# compiler emits other IL
    # for some constructs in Debug. A variant whose configuration isn't the reference's is therefore
    # checked against NativeAOT in its own configuration, built only for batches where it differs.
    same_config = {}
    for entry in list(mismatches):
        config = VARIANTS[entry["variant"]]["config"]
        if config == VARIANTS[reference]["config"]:
            continue
        check = next((v for v, spec in VARIANTS.items() if spec["codegen"] == "ryujit" and spec["config"] == config), None)
        if check is None:
            continue
        if check not in same_config:
            command, elapsed, error = builder.build(check, src_dir, slot)
            same_config[check] = builder.run(command, len(programs), [])[0] if command is not None else None
            log(f"  {batch_name} {check}: " + (f"built in {elapsed:.0f} s" if command is not None else "build failed"))
        if same_config[check] is not None and same_config[check].get(seeds.index(entry["seed"])) == entry["actual"]:
            log(f"  {batch_name} {entry['variant']} matches {check} where the {config} build differs from the reference: {entry['seed']}")
            mismatches.remove(entry)
    for m in oracle:
        log(f"  {batch_name} NativeAOT differs from CoreCLR {m['seed']}: NativeAOT '{m['expected']}', CoreCLR '{m['actual']}'")

    if mismatches or failures or oracle:
        keep = os.path.join(args.work, "mismatches", batch_name)
        if os.path.exists(keep):
            shutil.rmtree(keep)
        shutil.copytree(src_dir, keep)
        with open(os.path.join(keep, "result.json"), "w") as f:
            json.dump({"mismatches": mismatches, "nativeaot_vs_coreclr": oracle, "build_failures": failures}, f, indent=2)
        for variant, output in outputs.items():
            with open(os.path.join(keep, f"{variant}.out"), "w", encoding="utf-8") as f:
                f.write(output)
        for m in mismatches:
            log(f"  {batch_name} MISMATCH {m['seed']} {m['variant']}: expected '{m['expected']}', got '{m['actual']}'")
        for variant in failures:
            log(f"  {batch_name} BUILD FAILURE {variant}")
    elif args.sites:
        for variant, output in outputs.items():
            with open(os.path.join(src_dir, f"{variant}.out"), "w", encoding="utf-8") as f:
                f.write(output)
    return mismatches, failures


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--fuzzlyn", required=True, help="the Fuzzlyn executable")
    parser.add_argument("--config", default="Release", help="the configuration of the repository's build")
    parser.add_argument("--packages", help="the packages to test (default: artifacts/packages/<config>/Shipping)")
    parser.add_argument("--work", default=os.path.join(REPO_ROOT, "artifacts", "naot-llvm-fuzz"))
    parser.add_argument("--rid", default=("win-x64" if IS_WINDOWS else "linux-x64"))
    parser.add_argument("--variants",
                        help="comma-separated; compared with ryujit, or with the first one without ryujit "
                             "(default: jit,ryujit,llvm,llvm-debug, without jit for a RID of another architecture)")
    parser.add_argument("--batches", type=int, default=1)
    parser.add_argument("--batch-size", type=int, default=20)
    parser.add_argument("--jobs", type=int, default=1, help="batches built and run at the same time")
    parser.add_argument("--rotate", action="store_true",
                        help="build the variants after the first LLVM one in turns, one per batch, to cover more programs")
    parser.add_argument("--seed", type=int, help="the seed of the seed sequence (default: random)")
    parser.add_argument("--seeds", help="Fuzzlyn seeds (<number>[-<extension>,...]) separated by spaces or semicolons, to run instead")
    parser.add_argument("--sites", action="store_true", help="print every checksum site into <variant>.out")
    parser.add_argument("--timeout", type=int, default=120, help="seconds per run of a batch")
    parser.add_argument("--llvm-props", default="",
                        help="extra MSBuild properties for the LLVM variants, space-separated; for example "
                             "-p:IlcToolsPath=<repo>/artifacts/bin/coreclr/windows.x64.Release/ilc-published/ "
                             "to test the compiler of this checkout instead of the package's")
    args = parser.parse_args()

    # The CoreCLR variant runs on the repository's .NET, which only runs code of the host's architecture.
    host_arch = {"amd64": "x64", "x86_64": "x64", "aarch64": "arm64"}.get(platform.machine().lower(), platform.machine().lower())
    same_arch = args.rid.split("-")[-1] == host_arch
    args.variants = (args.variants or ("jit,ryujit,llvm,llvm-debug" if same_arch else "ryujit,llvm,llvm-debug")).split(",")
    for variant in args.variants:
        if variant not in VARIANTS:
            sys.exit(f"Unknown variant '{variant}'")
        if VARIANTS[variant]["codegen"] == "jit" and not same_arch:
            sys.exit(f"The '{variant}' variant runs on the host's .NET, which can't run {args.rid} code")
    args.work = os.path.abspath(args.work)
    packages = os.path.abspath(args.packages or os.path.join(REPO_ROOT, "artifacts", "packages", args.config, "Shipping"))
    uses_llvm = any(VARIANTS[v]["codegen"] == "llvm" for v in args.variants)
    package_version = find_package_version(packages) if uses_llvm else ""
    setup_work_dir(args.work, packages)
    builder = Builder(args, package_version)

    if args.seeds:
        seed_batches = [re.split(r"[\s;]+", args.seeds.strip())]
    else:
        base = args.seed if args.seed is not None else random.randrange(1 << 31)
        log(f"Seed sequence {base}")
        rng = random.Random(base)
        seed_batches = []
        for _ in range(args.batches):
            batch = []
            for _ in range(args.batch_size):
                extensions = rng.choice(EXTENSION_SETS)
                seed = str(rng.randrange(1 << 63))
                batch.append(f"{seed}-{extensions}" if extensions else seed)
            seed_batches.append(batch)

    total, mismatched, start = 0, set(), time.time()
    lock = threading.Lock()
    generator = concurrent.futures.ThreadPoolExecutor(max_workers=os.cpu_count())
    slots = list(range(args.jobs))

    def fuzz_batch(number, seeds):
        nonlocal total
        with lock:
            slot = slots.pop()
        try:
            batch_name = f"{int(start)}-{number}"
            log(f"Batch {batch_name}: {len(seeds)} programs")
            sources = list(generator.map(lambda s: generate(args.fuzzlyn, s), seeds))
            variants = batch_variants(args, number)
            mismatches, failures = run_batch(args, builder, batch_name, list(zip(seeds, sources)), slot, variants)
            with lock:
                total += len(seeds)
                mismatched.update(m["seed"] for m in mismatches)
                if failures:
                    mismatched.add(f"build failure in {batch_name}")
                with open(os.path.join(args.work, "summary.jsonl"), "a") as f:
                    f.write(json.dumps({"batch": batch_name, "rid": args.rid, "variants": variants,
                                        "programs": len(seeds), "mismatches": [m["seed"] for m in mismatches],
                                        "build_failures": list(failures)}) + "\n")
        finally:
            with lock:
                slots.append(slot)

    with concurrent.futures.ThreadPoolExecutor(max_workers=args.jobs) as batches:
        for future in [batches.submit(fuzz_batch, n, seeds) for n, seeds in enumerate(seed_batches)]:
            future.result()
    generator.shutdown()

    log(f"{total} programs in {time.time() - start:.0f} s, {len(mismatched)} with mismatches or build failures")
    for seed in sorted(mismatched):
        log(f"  {seed}")
    return 1 if mismatched else 0


if __name__ == "__main__":
    sys.exit(main())
