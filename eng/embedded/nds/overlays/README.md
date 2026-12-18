# Build and test ARM9 overlays

Use this experimental DS packaging path for a single-threaded game built with NativeAOT-LLVM.
It operates on the Thumb objects emitted by [compile.sh](../../package-smoke/compile.sh).
No modifications to collections or entity classes are required. The loader reads code from
the game's own NitroFS image. The [design](../overlays.md) describes the longer-term safety goals.

## Run the custom collection test

Use the [console test prerequisites](../../package-smoke/README.md#build), Python 3.10 or later,
a host C compiler and Bash. Set DEVKITPRO, SDK and ILC as for the other DS package tests.
Use an output directory dedicated to this test. From the repository root run

```bash
ov="$PWD/eng/embedded/nds/overlays"
smoke="$PWD/eng/embedded/package-smoke"
python3 -B "$ov/test/test_banks.py"
export OUT="$PWD/artifacts/package-smoke/nds-entities"
mkdir -p "$OUT/src"
cp "$ov/test/Entities.csproj" "$ov/test/Entities.cs" "$OUT/src/"
dotnet build "$OUT/src/Entities.csproj" -c Release \
  -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false
bash "$smoke/compile.sh" nds "$OUT/src/bin/Release/net11.0/Entities.dll"
export NDS_OVERLAY_RULES="$ov/test/entities.json"
NDS_CODE_MODE=Plan bash "$smoke/link.sh" nds
NDS_CODE_MODE=Overlay bash "$smoke/link.sh" nds
```

With a runtime-only SDK supply the two reference sets as described in the package guide.
Static is the default. Plan writes overlay-plan/plan.json and leaves the previous ROM alone.
Overlay writes banks/plan.json, transformed copies of the input objects, a linked app.elf
and a checked app.nds. A failed build can leave an older app.nds in place.

Run app.nds in DS mode. In melonDS DS disable the homebrew SD card and use the interpreter
for the tested cartridge path. A flashcard or argv-based launch needs a working filesystem
driver for Calico's nitroromGetSelf. The smoke host expects a single banks.bin in NitroFS.
The linker warning about .ovpayload outside a load segment is expected. Keeping it outside
the boot image separates the ROM payload from the resident image.

The console should show PackageSmoke 100 followed by the loader counters.
The smoke test calls a custom visitor 64 times. Each visit uses three interface implementations.

| Rules | Managed source | Expected behavior |
| --- | --- | --- |
| [entities.json](test/entities.json) | Entities.cs | The visitor stays pinned while three implementations contend for one slot. Expect 193 loads and 63 hits. |
| [grouped.json](test/grouped.json) | Same DLL | The implementations share one bank. Expect two loads and 254 hits. |
| [exceptions.json](test/exceptions.json) | Build with -p:DefineConstants=OVERLAY_EH | Three recursive activations and an outer exception filter reach depth four. All finally blocks must run. |
| [hundred.json](test/hundred.json) | Replace the test copy using the command below | Ten instances out of 100 reachable types execute 640 updates with a checked result. |

```bash
python3 "$ov/test/generate.py" > "$OUT/src/Entities.cs"
```

After a source change rebuild the DLL and rerun compile.sh. For a rules-only change rerun
link.sh with the new NDS_OVERLAY_RULES. The large fixture uses ten consecutive types, which
pack together in the tested build. Other orderings can miss repeatedly even with the same
number of live objects. Load counts are workload and compiler dependent.

## Select code

Use [grouped.json](test/grouped.json) as a starting point. Use full ILC symbol names
from arm-none-eabi-nm on the input objects. Avoid broad patterns that pull in unused methods,
because selected sections are retained. The plan considers candidates before linker dead stripping.

| JSON field | Meaning |
| --- | --- |
| slots | Number of interchangeable slots, 1 through 255. |
| bytes | Uncompressed bytes per slot, a positive multiple of 32. Includes local call veneers. |
| depth | Maximum simultaneously active gated calls including recursion. Exceeding it stops execution. |
| reserve | Minimum free bytes below 0x02380000 after resident sections and the full cache. |
| banks | Required groups of methods selected by full-match Python regular expressions. Ambiguous or unmatched rules fail. An empty object allows automatic grouping only. |
| auto | Optional full-match expression for other candidates. Ineligible bodies stay resident and appear in the report. |
| weights | Optional map from full method names to nonnegative counts for packing priority. |
| preload | Optional list of named banks loaded before managed startup and locked until shutdown. Each consumes a permanent slot. |

A zero-entry plan fails. The script checks the Calico boot span and runtime high-water
address separately. NDS_RUNTIME_RESERVE adds headroom (default 16384 bytes) to the linked
host's NativeAOT window and main stack. The linker also enforces the rules file's reserve.
These are minimum bounds. Include the game's other arenas and platform requirements when
choosing the reserve. A successful link cannot bound arbitrary dynamic allocations.

If placement fails, inspect conflicts and each entry's calls in plan.json. The asterisk denotes
an indirect target. A call outside the selected set can potentially reenter any bank unless
it is a known non-callback compiler helper. The planner propagates nested calls, checks a
coloring certificate and rejects a conflict it cannot place. This conservative policy can
reject valid games. A failed coloring does not establish a minimum RAM requirement.

## Record a development trace

Set NDS_TRACE_ENTRIES=8192 during an Overlay link to reserve 32 KiB of event storage.
Leave it unset for production. Capture a raw 4 MiB main RAM dump after a completed set of
calls using an emulator and retain the matching banks directory. Then run

```bash
python3 "$ov/banks.py" profile --out "$OUT/banks" capture.ram
NDS_OVERLAY_RULES="$OUT/banks/profile.json" NDS_CODE_MODE=Overlay bash "$smoke/link.sh" nds
```

The decoder checks layout identity and balanced returns. A truncated trace is rejected.
events.json records gate order, enter or exit and cache misses. profile.json adds entry
counts to the same rules. Profiles only influence placement. They cannot exclude possible
targets. Counters do not measure storage latency.

## Implementation boundary

The packager redirects global Thumb function symbols to resident ARM entry points.
A gate saves the caller's return address in a bounded activation stack. It restores the
original stack arguments, calls the pinned Thumb body and returns through resident cleanup.
External Thumb calls use PC-relative calls to local absolute-address veneers, so a body
can occupy any aligned slot. The linker resolves resident addresses and TLS offsets.
The packer checks gate identity, payload sizes and instruction bytes outside literal relocations.
The loader checks payload bounds and checksums, flushes data cache, invalidates instruction
cache and selects unpinned victims with a bounded clock scan.

Use trusted compiler-generated ARMv5TE Thumb objects, soft float, emulated exceptions and
one ARM9 execution context. Keep storage, interrupts, GC, scheduling, constructors needed
by the loader and native callbacks resident. Audit these restrictions in the host.
The tool cannot prove arbitrary native callback contracts, inline assembly, escaped pointers,
hidden suspended stacks or every indirect target. Native unwinding, longjmp over a gate,
concurrent bank access and overlay calls inside IRQs are unsupported. The runtime checks
the CPU mode and owning thread and rejects loader reentry. A stopped loader leaves
nds_fault in RAM.

| Fault | Cause |
| --- | --- |
| 1 | No unprotected victim |
| 2 or 3 | Storage failure or checksum mismatch |
| 4 or 5 | Wrong context, reentry, exhausted activation capacity or bad entry |
| 6 through 8 | Invalid bank, entry offset or cache mapping |
| 9 through 11 | Unbalanced exit, invalid pin or preload during an activation |

This is a package-link experiment. It does not yet include the complete ILC provenance
analysis, per-phase no-I/O proof, independent native control-flow verifier, emergency
stack or bounded storage timeout in the design. Test storage latency and cache coherency
on original hardware before relying on frame deadlines.
