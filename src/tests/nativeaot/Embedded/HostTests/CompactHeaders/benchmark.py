# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Compare 32-bit embedded allocators on Linux. Write one CSV row per process."""

import csv
import os
from pathlib import Path
import subprocess
import sys


def main():
    source = Path(__file__).resolve().parent
    build = Path(sys.argv[1]).resolve()
    binaries = {}
    for layout in ("OFF", "ON"):
        directory = build / layout
        subprocess.run([
            "cmake", "-G", "Ninja", "-S", source, "-B", directory,
            "-DCMAKE_BUILD_TYPE=Release", "-DEMBEDDED_HEADER_BENCHMARK=ON",
            f"-DNAOT_EMBEDDED_COMPACT_OBJECT_HEADERS={layout}",
        ], check=True, stdout=sys.stderr)
        subprocess.run(["cmake", "--build", directory, "-j", "6"], check=True, stdout=sys.stderr)
        binaries[layout] = directory / "compactheaders"

    os.sched_setaffinity(0, {min(os.sched_getaffinity(0))})
    out = csv.writer(sys.stdout)
    out.writerow(["run", "layout", "payload", "stride", "live_estimate", "peak_commit",
                  "resident_window_kib", "peak_rss_kib", "build_ns", "walk_ns", "full_gc_us", "churn_ns"])
    for trial in range(22):
        for payload in map(int, os.getenv("HEADER_PAYLOADS", "4,12,60,252").split(",")):
            for layout in (("OFF", "ON") if trial % 2 == 0 else ("ON", "OFF")):
                args = [binaries[layout], str(payload)]
                line = subprocess.check_output(args, text=True, timeout=60).strip()
                if trial >= 2:
                    out.writerow([trial - 1, layout, *line.split(",")])


if __name__ == "__main__":
    main()
