"""Report ROM bytes and raw Calico ticks from 4 MiB DS main RAM dumps."""

import csv
from pathlib import Path
from statistics import median
import struct
import subprocess
import sys


def samples(folder):
    symbols = subprocess.check_output(
        ["arm-none-eabi-nm", str(folder / "benchmark.elf")], text=True)
    offsets = {}
    for line in symbols.splitlines():
        fields = line.split()
        if len(fields) == 3 and fields[2].startswith("nds_"):
            offsets[fields[2]] = int(fields[0], 16) - 0x02000000

    for dump in sorted(folder.glob("*.ram")):
        data = dump.read_bytes()
        if len(data) != 4 * 1024 * 1024 or struct.unpack_from("<I", data, offsets["nds_complete"])[0] != 1:
            raise ValueError(f"{dump} is not a completed benchmark")
        hz, = struct.unpack_from("<I", data, offsets["nds_tick_frequency"])
        ticks = struct.unpack_from("<9I", data, offsets["nds_ticks"])
        if not hz or not all(ticks):
            raise ValueError(f"{dump} has invalid timer data")
        yield dump.name, hz, ticks


def main():
    writer = csv.writer(sys.stdout)
    writer.writerow(["profile", "rom_bytes", "dump", "hz", "median_ms_per_probe"] +
                    [f"ticks_{i + 1}" for i in range(9)])
    for path in sys.argv[1:]:
        folder = Path(path)
        size = (folder / "probe.nds").stat().st_size
        if not any(folder.glob("*.ram")):
            raise ValueError(f"No main RAM dump in {folder}")
        for name, hz, ticks in samples(folder):
            writer.writerow([folder.name, size, name, hz, f"{median(ticks) * 1000 / (4 * hz):.5f}", *ticks])


if __name__ == "__main__":
    main()
