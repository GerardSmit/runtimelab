# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Run matched WASI frame workloads in fresh Node processes."""

import argparse
import csv
import ctypes
import hashlib
import json
import platform
import re
import subprocess
import sys
from pathlib import Path
from statistics import median

HERE = Path(__file__).resolve().parent
MODES = ("Workstation", "Batch", "LowLatency", "SharedOnly", "Worker")
FLAGS = ("--workstation", "--batch", "--low-latency", "--low-latency", "--worker")
WORKLOADS = ((2000, 500), (12000, 500), (2000, 100))
CHECKSUMS = {2000: "FCF3613E", 12000: "CC96E6C4"}
FRAMES = 6000
WARMUP = 1000


def system_times():
    """Return total and idle CPU ticks, or None where unavailable."""
    if sys.platform == "win32":
        idle, kernel, user = (ctypes.c_ulonglong() for _ in range(3))
        if ctypes.windll.kernel32.GetSystemTimes(
            ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user)
        ):
            return kernel.value + user.value, idle.value
    elif sys.platform.startswith("linux"):
        try:
            with open("/proc/stat", encoding="ascii") as f:
                ticks = [int(value) for value in f.readline().split()[1:9]]
            return sum(ticks), sum(ticks[3:5])
        except OSError:
            pass
    return None


def verify_files():
    reference = json.loads((HERE / "reference-hashes.json").read_text())
    hashes = {}
    for filename, expected in reference["hashes"].items():
        hashes[filename] = hashlib.sha256((HERE / filename).read_bytes()).hexdigest()
        if hashes[filename] != expected:
            raise SystemExit(f"Unexpected SHA-256 for {filename}. Use a fresh checkout.")
    version = subprocess.check_output(["node", "--version"], text=True).strip()
    if version != reference["node"]:
        print(f"Using Node {version}. Reference runs used {reference['node']}.")
    return dict(node=version, os=platform.platform(), python=platform.python_version(), hashes=hashes)


def measure(run, position, mode, actors, budget):
    app = "FrameWorker.wasm" if mode >= 3 else "FramePrivate.wasm"
    cmd = ["node", "--no-warnings", "run.mjs", app, FLAGS[mode],
           str(actors), str(FRAMES), str(WARMUP), str(budget)]
    start = system_times()
    output = subprocess.check_output(cmd, cwd=HERE, encoding="utf-8", timeout=90)
    end = system_times()
    busy = None
    if start and end and end[0] > start[0]:
        busy = round(100 * (1 - (end[1] - start[1]) / (end[0] - start[0])), 2)

    values = {}
    for line in output.splitlines():
        if line.startswith(("RESULT ", "HOST ", "WORKER ")):
            for pair in line.split()[1:]:
                key, value = pair.split("=", 1)
                if line.startswith("HOST ") and key == "linearBytes":
                    key = "endBytes"
                if key not in ("mode", "checksum"):
                    value = float(value) if "." in value else int(value)
                values[key] = value

    expected = dict(mode=MODES[min(mode, 2)], actors=actors, frames=FRAMES,
                    warmup=WARMUP, budgetUs=budget, checksum=CHECKSUMS[actors])
    if any(values.get(k) != v for k, v in expected.items()):
        raise RuntimeError(f"Unexpected workload or result for {MODES[mode]}: {output}")
    if mode == 4:
        if values.get("marks", 0) <= 0 or values.get("sweeps", 0) <= 0:
            raise RuntimeError(f"Missing background jobs: {output}")
    elif "marks" in values or "sweeps" in values:
        raise RuntimeError(f"Unexpected worker activity: {output}")
    return dict(values, run=run, position=position, variant=MODES[mode], busy=busy)


def write_csv(path, rows):
    with path.open("x", encoding="utf-8", newline="") as stream:
        writer = csv.DictWriter(stream, fieldnames=rows[0].keys())
        writer.writeheader()
        writer.writerows(rows)


def summarize(rows, summary_path, paired_path):
    summary, paired = [], []
    for actors, budget in WORKLOADS:
        groups = {name: [] for name in MODES}
        for row in rows:
            if row["actors"] == actors and row["budgetUs"] == budget:
                groups[row["variant"]].append(row)
        for name, group in groups.items():
            entry = dict(actors=actors, budget=budget, variant=name, n=len(group))
            for key in ("meanUs", "p99Us", "p999Us", "maxUs", "endBytes", "cpuMs",
                        "pauseMs", "gc0", "gc2", "overBudget", "completed", "busy"):
                numbers = [r[key] for r in group if r[key] is not None]
                entry[key] = round(median(numbers), 3) if numbers else None
            for key in ("marks", "sweeps", "missed60"):
                entry[key] = sum(r.get(key, 0) for r in group)
            entry["linearMiB"] = entry["endBytes"] / 1048576
            entry["durationMs"] = round(median(r["meanUs"] for r in group) * FRAMES / 1000, 2)
            summary.append(entry)
        for ref in MODES[:-1]:
            for key in ("meanUs", "p99Us", "p999Us", "endBytes", "cpuMs"):
                changes = [(w[key] / r[key] - 1) * 100
                           for w, r in zip(groups["Worker"], groups[ref])
                           if w["run"] == r["run"] and r[key] > 0]
                paired.append(dict(actors=actors, budget=budget, reference=ref, metric=key,
                                   pairedPct=round(median(changes), 2) if changes else None,
                                   wins=sum(v < 0 for v in changes), pairs=len(changes)))
    write_csv(summary_path, summary)
    write_csv(paired_path, paired)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("label", help="Unused output prefix, for example idle")
    parser.add_argument("rounds", type=int, nargs="?", default=10)
    args = parser.parse_args()
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]*", args.label) or args.rounds < 1:
        parser.error("Use a simple filename prefix and a positive number of rounds.")
    paths = [HERE / (args.label + suffix)
             for suffix in (".jsonl", "-hashes.json", "-summary.csv", "-paired.csv")]
    if any(path.exists() for path in paths):
        parser.error("Output already exists. Use a fresh label to keep earlier measurements.")
    raw, hashes, summary, paired = paths
    metadata = verify_files()
    with hashes.open("x", encoding="utf-8") as f:
        json.dump(metadata, f, indent=2)
    rows = []
    # Rotate the five modes and reverse each second round. Over ten rounds
    # every mode appears twice in each execution position.
    order = (0, 1, 4, 2, 3)
    with raw.open("x", encoding="utf-8") as out:
        for run in range(args.rounds):
            for actors, budget in (WORKLOADS if run % 2 == 0 else WORKLOADS[::-1]):
                for pos, index in enumerate(order if run % 2 == 0 else order[::-1]):
                    mode = (index + run // 2) % len(MODES)
                    row = measure(run, pos, mode, actors, budget)
                    rows.append(row)
                    out.write(json.dumps(row) + "\n")
                    out.flush()
            loads = [r["busy"] for r in rows if r["busy"] is not None]
            load = f"{median(loads):.1f}%" if loads else "unavailable"
            print(f"{len(rows)} runs complete. Median host CPU {load}.", flush=True)
    summarize(rows, summary, paired)


if __name__ == "__main__":
    main()
