#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Run the Wii U package smoke or concurrency RPX in a fresh Linux Cemu profile."""

import argparse
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time

import report


def run(args):
    with tempfile.TemporaryDirectory(prefix="naot-cemu-") as home:
        env = dict(os.environ, HOME=home, XDG_CONFIG_HOME=home + "/config",
                   XDG_DATA_HOME=home + "/data", XDG_CACHE_HOME=home + "/cache")
        config = Path(home, "config/Cemu")
        config.mkdir(parents=True)
        # Enable OSReport (bit 17) and OpenGL without touching the user's profile.
        (config / "settings.xml").write_text(
            "<content><logflag>131073</logflag><Graphic><api>0</api></Graphic></content>")
        log = Path(home, "data/Cemu/log.txt")
        command = [args.cemu, "-g", str(args.rpx.resolve(strict=True))]
        interpreter = args.interpreter
        if not interpreter and not args.recompiler:
            version = subprocess.check_output([args.cemu, "--version"], env=env, text=True, timeout=15).strip()
            if version == "2.6":
                if args.cores > 1:
                    raise ValueError("Use a newer Cemu build for multicore stress. The 2.6 recompiler loses increments.")
                print("Cemu 2.6 detected. Using its interpreter for this run.", flush=True)
                interpreter = True
        if interpreter:
            command.append("--force-interpreter")
        with subprocess.Popen(command, env=env) as process:
            try:
                deadline = time.monotonic() + args.timeout
                while time.monotonic() < deadline:
                    if log.exists():
                        output = log.read_text(errors="replace")
                        if re.search(r"PackageSmoke 100 0\b", output):
                            if args.cores > 1 and "CPU-Mode: Multi-core recompiler" not in output:
                                raise ValueError("Multi-core recompiler required for parallel stress")
                            # Cemu logs the configured CPU mode even when the command line overrides it.
                            if interpreter and "Recompiler disabled" not in output:
                                raise ValueError("Cemu did not select the interpreter")
                            if args.mode == "package":
                                stages = re.findall(r"PackageSmoke (-?\d+) ", output)
                                if not all(stage in stages for stage in ("5", "6", "7", "8", "9")):
                                    raise ValueError("Missing Task.Yield, delay or thread pool progress markers")
                            else:
                                report.validate(report.read_log(log), args.mode, args.cores)
                            return
                    if process.poll() is not None:
                        raise RuntimeError(f"Cemu exited before success ({process.returncode})")
                    time.sleep(0.2)
                raise TimeoutError("No PackageSmoke 100 result before timeout")
            finally:
                if process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait()
                if log.exists():
                    for line in log.read_text(errors="replace").splitlines():
                        if any(key in line for key in ("Init Cemu", "CPU-Mode:", "Recompiler disabled", "PackageSmoke ", "bench,")):
                            print(line)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("package", "async", "stress", "scenes"))
    parser.add_argument("rpx", type=Path)
    parser.add_argument("--cemu", default="Cemu")
    parser.add_argument("--timeout", type=int, default=90, help="seconds per launch")
    parser.add_argument("--cores", type=int, choices=(1, 2, 3), default=1)
    cpu = parser.add_mutually_exclusive_group()
    cpu.add_argument("--interpreter", action="store_true", help="diagnostic single-core control")
    cpu.add_argument("--recompiler", action="store_true", help="explicitly test the recompiler even on Cemu 2.6")
    args = parser.parse_args()
    if args.cores > 1 and (args.interpreter or args.mode != "stress"):
        parser.error("--cores above 1 requires stress with the recompiler")
    run(args)
