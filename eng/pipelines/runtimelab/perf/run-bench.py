#!/usr/bin/env python3
"""Compares the speed of NativeAOT-LLVM with NativeAOT (RyuJIT) on the microbenchmarks in Program.cs.

Publishes the benchmarks once per compiler (the LLVM one from this repository's packages, as in
test-packages.ps1; RyuJIT from the SDK's own packages), runs the executables in turns and prints a
Markdown table with the best time per operation of each benchmark and the ratio to NativeAOT
(below 1 means faster than NativeAOT). With a WebAssembly --rid (wasi-wasm, browser-wasm) there is no NativeAOT
baseline: the first column is the LLVM build and the ratios are to it, so variants show the effect of a change.

Examples:
  python run-bench.py --runs 3
  python run-bench.py --runs 5 --filter Dictionary --no-build
  python run-bench.py --rid win-x86 --runs 5   # 32-bit native, with the x86 packages
  python run-bench.py --rid wasi-wasm          # runs wasmtime
  # The default mode instead of OptimizationPreference=Speed:
  python run-bench.py --llvm-variant "default=-p:OptimizationPreference="
  # Also compare a build with the compiler of this checkout instead of the package's:
  python run-bench.py --llvm-variant "tree=-p:IlcToolsPath=<repo>/artifacts/bin/coreclr/windows.x64.Release/ilc-published/"
"""

import argparse
import glob
import os
import shutil
import subprocess
import sys

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
REPO_ROOT = os.path.abspath(os.path.join(SCRIPT_DIR, "..", "..", "..", ".."))
IS_WINDOWS = os.name == "nt"
EXE = ".exe" if IS_WINDOWS else ""


def output_file(rid):
    """The file the benchmarks run from."""
    if rid == "wasi-wasm":
        return "Bench.wasm"
    if rid == "browser-wasm":
        return "Bench.js"
    return "Bench" + EXE


def run_command(rid, exe, extra):
    if rid == "wasi-wasm":
        return ["wasmtime", "run", "-S", "http", exe] + extra
    if rid == "browser-wasm":
        return [os.environ.get("NODEJS_EXECUTABLE") or "node", exe] + extra
    return [exe] + extra


def find_package_version(packages):
    # The digit leaves out the packages with a longer name, such as Microsoft.DotNet.ILCompiler.LLVM.Wasi.
    for path in glob.glob(os.path.join(packages, "Microsoft.DotNet.ILCompiler.LLVM.[0-9]*.nupkg")):
        name = os.path.basename(path)
        if not name.endswith(".symbols.nupkg"):
            return name[len("Microsoft.DotNet.ILCompiler.LLVM."):-len(".nupkg")]
    sys.exit(f"Microsoft.DotNet.ILCompiler.LLVM package not found in '{packages}'")


def setup_work_dir(work, packages):
    """Keeps the repository's MSBuild files and package settings out of the projects (see test-packages.ps1)."""
    os.makedirs(work, exist_ok=True)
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


def publish(args, env, package_version, name, codegen, extra):
    project_dir = os.path.join(args.work, name)
    os.makedirs(project_dir, exist_ok=True)
    shutil.copy(os.path.join(SCRIPT_DIR, "Bench.csproj"), project_dir)
    out_dir = os.path.join(project_dir, "out")
    exe = os.path.join(out_dir, output_file(args.rid))
    if args.no_build and os.path.exists(exe):
        return exe
    if os.path.exists(out_dir):
        shutil.rmtree(out_dir)
    command = [os.path.join(REPO_ROOT, ".dotnet", "dotnet" + EXE), "publish", "Bench.csproj", "-c", "Release",
               "-r", args.rid, "-o", out_dir, "-nologo", "-clp:ErrorsOnly", f"-p:Codegen={codegen}",
               f"-p:BenchSourceDir={SCRIPT_DIR}", f"-p:IlcLlvmPackageVersion={package_version}"] + extra
    result = subprocess.run(command, cwd=project_dir, env=env)
    if result.returncode != 0:
        sys.exit(f"Publishing the {name} benchmarks failed")
    return exe


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--config", default="Release", help="the configuration of the repository's build")
    parser.add_argument("--packages", help="the packages to test (default: artifacts/packages/<config>/Shipping)")
    parser.add_argument("--work", default=os.path.join(REPO_ROOT, "artifacts", "naot-llvm-bench"))
    parser.add_argument("--rid", default=("win-x64" if IS_WINDOWS else "linux-x64"))
    parser.add_argument("--runs", type=int, default=3, help="runs of each executable, in turns")
    parser.add_argument("--filter", help="only the benchmarks whose name contains this")
    parser.add_argument("--no-build", action="store_true", help="reuse the executables of an earlier run")
    parser.add_argument("--no-llvm", action="store_true", help="leave out the LLVM publish of the packages")
    parser.add_argument("--llvm-variant", action="append", default=[], metavar="NAME=PROPS",
                        help="another LLVM publish to compare, with its own MSBuild properties (space-separated)")
    parser.add_argument("--output", help="also write the table to this file")
    args = parser.parse_args()
    args.work = os.path.abspath(args.work)

    packages = os.path.abspath(args.packages or os.path.join(REPO_ROOT, "artifacts", "packages", args.config, "Shipping"))
    package_version = find_package_version(packages)
    setup_work_dir(args.work, packages)
    env = dict(os.environ)
    env.update({"DOTNET_ROOT": os.path.join(REPO_ROOT, ".dotnet"), "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                "DOTNET_NOLOGO": "1", "MSBUILDDISABLENODEREUSE": "1", "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER": "1",
                "NUGET_PACKAGES": os.path.join(args.work, "packages")})

    # WebAssembly has no NativeAOT (RyuJIT) target.
    executables = {}
    if not args.rid.endswith("-wasm"):
        executables["ryujit"] = publish(args, env, package_version, "ryujit", "ryujit", [])
    if not args.no_llvm:
        executables["llvm"] = publish(args, env, package_version, "llvm", "llvm", [])
    for variant in args.llvm_variant:
        name, _, props = variant.partition("=")
        executables[name] = publish(args, env, package_version, name, "llvm", props.split())

    best = {name: {} for name in executables}
    reference_name = next(iter(executables))
    order = []
    for run in range(args.runs):
        for name, exe in executables.items():
            command = run_command(args.rid, exe, [args.filter] if args.filter else [])
            # Above other work on the machine, such as builds, which would otherwise add noise.
            flags = subprocess.HIGH_PRIORITY_CLASS if IS_WINDOWS else 0
            output = subprocess.run(command, capture_output=True, text=True, check=False, creationflags=flags).stdout
            for line in output.splitlines():
                parts = line.split()
                if len(parts) != 2:
                    continue
                bench, ns = parts[0], float(parts[1])
                if bench not in order:
                    order.append(bench)
                best[name][bench] = min(best[name].get(bench, ns), ns)
            print(f"run {run + 1}/{args.runs}: {name} done", file=sys.stderr, flush=True)

    names = list(executables)
    reference_title = "NativeAOT" if reference_name == "ryujit" else reference_name
    header = [f"{reference_title} (ns)"] + [c for n in names[1:] for c in (f"{n} (ns)", f"{n} / {reference_title}")]
    lines = ["| Benchmark | " + " | ".join(header) + " |",
             "|---|---:|" + "---:|---:|" * (len(names) - 1)]
    for bench in order:
        reference = best[reference_name].get(bench)
        cells = [f"{reference:.3f}" if reference is not None else "n/a"]
        for name in names[1:]:
            value = best[name].get(bench)
            cells.append(f"{value:.3f}" if value is not None else "n/a")
            cells.append(f"{value / reference:.2f}" if value is not None and reference else "n/a")
        lines.append(f"| {bench} | " + " | ".join(cells) + " |")
    table = "\n".join(lines)
    print(table)
    if args.output:
        with open(args.output, "w") as f:
            f.write(table + "\n")


if __name__ == "__main__":
    main()
