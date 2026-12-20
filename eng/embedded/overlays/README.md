# Build and test code overlays

Code overlays let a single-threaded game built with NativeAOT-LLVM run more managed code
than fits in RAM. The planner moves the bodies of selected methods into banks kept in
storage. Every call reaches them through a resident gate, which loads the bank into one of
a fixed number of interchangeable RAM slots on demand. Frozen string literals can stay in
storage too. No modifications to collections or entity classes are required. The
[design](design.md) describes the longer-term safety goals.

The mechanism is shared by the embedded targets. A console plugs in a backend; the
Nintendo DS (ARM9) is the first one. The examples below use it.

| Part | Shared, in eng/embedded/overlays | Per console, in eng/embedded/<os>/overlays |
| --- | --- | --- |
| Planner | planner.py: selection, grouping, capacity proof, packing, profiles; literals.py | backend.py: call relocation and veneers, gates, linker script, storage layout, image checks, defaults |
| Runtime | overlays.c, overlays.h: the slot cache, restoration, prefetch, literal cache | overlay-backend.h: clock, CPU mode, thread, cache maintenance, address ranges, settings; the storage reader; the gate stub |
| Compiler | `--codegenopt:LlvmMovableCode=1`, `--codegenopt:LlvmLazyLiterals=1` | |

The DS backend operates on the ARMv5TE Thumb objects emitted by
[compile.sh](../package-smoke/compile.sh). It reads banks.bin from the game's own NitroFS
image (nds/overlays/storage.c) and enters bodies through ARM9 Thumb gates (nds/overlays/gate.S).

### Add a console

Write eng/embedded/<os>/overlays/backend.py with the names that planner.py uses from the DS
backend: the ELF machine, call and absolute relocations, `relocate`, `gate_bytes`, `gate_source`,
`link_script`, `check_gate`, `check_veneers`, the storage and RAM layout, `DEFAULTS` and
`COMMANDS` for the image checks. Write overlay-backend.h with the macros listed in
[overlays.h](overlays.h), a storage reader implementing `overlay_read` and `overlay_fail`,
and a gate stub that calls `overlay_enter` and `overlay_leave` around the body. Then link
them in the console's branch of [link.sh](../package-smoke/link.sh) like the DS does.

### Per-console settings

The rules file can set every size. The ones it leaves out come from the console's defaults.

| Setting | Where | DS default |
| --- | --- | --- |
| slots, bytes, depth, reserve | `DEFAULTS` in backend.py, or the rules | 4 slots of 8192 B, depth 64, reserve 1,114,112 B |
| Total memory for slots and reserve | `MEMORY_LIMIT` in backend.py | 0x380000 (main RAM below the ARM7 area) |
| Storage sector size | `SECTOR_BYTES` in backend.py, `OVERLAY_SECTOR_BYTES` in overlay-backend.h | 512 |
| Prefetch budget of `overlay_prefetch_default` | `OVERLAY_PREFETCH_BUDGET` | 2048 Calico ticks, about a quarter of a frame |
| Literal sectors cached in RAM | `OVERLAY_LITERAL_PAGES` | 8 |
| Allocation block for short literals | `OVERLAY_LITERAL_SLAB` | 2048 B |
| Read cost estimate for prefetch | `OVERLAY_READ_COST`, `OVERLAY_COMPACT_COST` | 180 + bytes/7 and 600 + bytes/7 ticks |

Set the variables of the same name for link.sh to override `OVERLAY_PREFETCH_BUDGET`,
`OVERLAY_LITERAL_PAGES` and `OVERLAY_LITERAL_SLAB` for one build.

## Run the custom collection test

Use the [console test prerequisites](../package-smoke/README.md#build), Python 3.10 or later,
a host C compiler and Bash. Set DEVKITPRO, SDK and ILC as for the other DS package tests.
Use an output directory dedicated to this test. From the repository root run

```bash
ov="$PWD/eng/embedded/overlays"
smoke="$PWD/eng/embedded/package-smoke"
python3 -B "$ov/test/test_planner.py"
export OUT="$PWD/artifacts/package-smoke/nds-entities"
mkdir -p "$OUT/src"
cp "$ov/test/Entities.csproj" "$ov/test/Entities.cs" "$OUT/src/"
dotnet build "$OUT/src/Entities.csproj" -c Release \
  -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false
bash "$smoke/compile.sh" nds "$OUT/src/bin/Release/net11.0/Entities.dll"
python3 -B "$PWD/eng/embedded/nds/overlays/test/publish.py" "$OUT" -v
export OVERLAY_RULES="$ov/test/entities.json"
OVERLAY_MODE=Plan bash "$smoke/link.sh" nds
OVERLAY_MODE=Overlay bash "$smoke/link.sh" nds
```

With a runtime-only SDK supply the two reference sets as described in the package guide.
Static is the default. Plan writes overlay-plan/plan.json and leaves the previous ROM alone.
Overlay writes banks/plan.json, transformed copies of the input objects, a linked app.elf
and a checked app.nds. Static and Overlay package into a temporary directory on the
output filesystem. Both check the ARM9 bytes against the linked ELF and check the
ARM7 range. Overlay also checks the NitroFS bank payload. Only a successful check
replaces app.nds. Always check the exit status because a previous ROM survives
failure and intermediate files such as app.elf may already have changed.

The publish test uses temporary copies of the compiled Entities objects. It exercises
all [publish diagnostics](design.md#publish-failures), including a linker overflow,
a failed packager and corrupt output. It does not need an emulator.

Run `app.nds` in DS mode. In melonDS DS use the interpreter and test both
settings of **Homebrew SD card**. The disabled setting uses direct cartridge reads.
The enabled setting exercises the DLDI driver and FAT filesystem used by flashcarts.

The overlay host opens the ROM before preloading code. On a flashcart, launch it with
a DLDI-capable menu. If the menu omits the filename, put `app.nds` in the microSD root.
To use another name, set `NDS_ROM_FILENAME=Game.nds` before linking and copy the output
to the card as `Game.nds`. This variable sets the fallback filename only. A matching
launcher path takes priority. The console displays a storage error if the FAT volume,
ROM header, NitroFS or `banks.bin` cannot be read. Use a fresh copy of the complete ROM.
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
link.sh with the new OVERLAY_RULES. The large fixture uses ten consecutive types, which
pack together in the tested build. Other orderings can miss repeatedly even with the same
number of live objects. Load counts are workload and compiler dependent.

Use `generate.py --wide` with the same hundred.json rules to test 600 implementations
and dispatch to the final ten. This exercises the second group of resident Thumb gates.

## Package a native host and data

Set `NDS_DRIVER` to an ARM9 archive providing `package_smoke_run` and any native
callbacks required by your assembly. Set `NDS_NITROFS` to a directory of assets.
Keep it separate from OUT. The root name `banks.bin` is reserved for the loader.
Mount the cartridge with `nitroFSMount(nitroromGetSelf())` before using `nitro:/`.
The driver and code loader share the ROM handle opened before preload.

Rebuild System.Native for DS. File reads, positional reads, seeks, metadata and
directory enumeration use newlib. Positional reads save and restore the cursor,
so keep descriptor access single-threaded. Writes require a writable device.
File locking, preallocation, symlinks and dynamic loading are unsupported.
A native host can override the weak loader functions with a static registry.

Run the filesystem checks from the repository root with

```bash
t=$(mktemp -d)
cc -Wall -Wextra -Werror -Isrc/native -Isrc/native/libs/Common eng/embedded/nds/test-pal.c -o "$t/check"
(cd "$t" && ./check)
```

For ARM9, build the same source with the DS toolchain and libfat. Put a file
named file.txt containing exactly `abcdef` in the NitroFS root. Expect
`DS PAL result 0` on the console. Other values identify the failing source line.

For mixed bank sizes, set `restoreOnReturn` to true, omit preloads and add
`"smallSlots": 4, "smallBytes": 8192` to the rules. These four extra slots
cost 32 KiB plus bookkeeping. Small banks use their own replacement queue.
Use a multiple of 32 below the normal slot size and at most 255 slots in total.

Set `"packHot": true` to fill the first large bank from weighted automatic
methods. Methods too large for a small slot go first, then the remaining
methods in descending weight order. Explicit bank assignments stay intact.
This helps when a workload otherwise cycles through more small banks than
the cache can hold. Measure both startup and play. A cold large method can
evict the whole hot bank in a single-slot configuration. The loader indexes
the first 512 gates directly where possible, using at most 512 extra bytes.

When small routines repeatedly displace each other during loading, try
`"pagesPerSlot": 4, "pageWeight": 100` with at least two small slots.
The planner groups automatic methods with weights from 1 through 100 into
page-sized banks after filling the large hot bank. Larger methods in this
range get their own bank. Zero-weight code cannot fill unused page space.
Choose a page count from 2 through 16. The page size rounds down to a
multiple of 32 bytes. Whole banks can use the remaining tail space.
Count each page against the 255-location limit.

The entire small arena is available for adjacent pages. A bank may span
a slot boundary. Only its first page owns the mapping. A nested call
cannot overwrite any part of a pinned page run. Large banks can also
use runs of idle pages. If the arena cannot fit a demand load, a fixed
large slot can hold a bank of either size. At saturation the loader
temporarily suspends a caller there and restores it at its original
address before returning. Watch `overlay_restores` for repeated spills.

ARM9 paged builds use ITCM for gate entry and return and a 256-entry
target cache in DTCM. Check both sections in the link map. The packer
aligns banks to card sectors and shortens eligible Thumb calls between
methods in the same bank. Rebuild the loader, ELF and NitroFS together.

### Prepare banks between frames

Use a paged cache and an optional `prefetch` map for predictable transitions.
Set each key to a method in the scene leading up to it. List methods
needed in the next scene in order of importance. Use full ILC symbol
names. The planner resolves names to banks, drops missing entries and
duplicates, and merges lists that share an anchor bank.

Call `overlay_prefetch(remaining_ticks)` once per frame on the owning thread,
or `overlay_prefetch_default()` to use the console's budget,
after returning from managed code. Pass the time left in Calico system
ticks, including zero on a late frame. Use a weak import in a host that
also runs without hints. The latest anchor bank used that frame selects
the list. Speculative loads protect live callers and banks used in the last
seven frames of the same phase. Switching phases retains the last two frames.
If a larger bank cannot fit in a contiguous run, the loader can move up to
two single-page banks into cold gaps. This only happens between frames
with an empty call stack. Demand loads can still replace any unpinned bank.
The budget accounts for elapsed time and estimates the next read. A card
read already in progress can still overrun. Measure `overlay_prefetched` and
`overlay_prefetch_bytes` alongside demand loads and presentation intervals.
An unavailable or incomplete hint never changes call eligibility.

Set `NDS_WINDOW_KB` at link time to override the DS host's GC window in
4 KiB increments. Reducing the window by 96 KiB can fund twelve additional
8 KiB slots plus a small increase in bookkeeping from the remaining budget.
Adjust the rules' runtime reserve to include the new window, stack and native
allocations. Check the GC segment sizes and retest startup and peak workloads.
The link checks cannot prove the game has enough space for live objects.

## Reduce memory at compile time

Rebuild ILC and its LLVM32 JIT together. The switches below are optional. Set them
when running compile.sh, then link the resulting objects with the same SDK.

```bash
EMBEDDED_STATIC_TYPES=ON OVERLAY_CODE=ON bash "$smoke/compile.sh" nds \
  "$OUT/src/bin/Release/net11.0/Entities.dll"
```

* The implicit Stream.CopyTo buffer is a per-console setting,
  `NAOT_EMBEDDED_STREAM_COPY_BUFFER_SIZE` in the console's toolchain file. The DS
  uses 8 KiB, even for short seekable streams; the other consoles keep the library's
  default. The SDK carries it as stream-buffers.xml. Set EMBEDDED_STREAM_COPY_BUFFER_SIZE
  for compile.sh to use another size, or 0 for the default, in one build. Explicit buffer
  sizes are unchanged. A small buffer reduces shared pool allocations for large copies at
  the cost of more reads.
* EMBEDDED_STATIC_TYPES selects `--feature:Internal.Runtime.EmbeddedStaticTypes=true` with
  `--reflectiondata:none`. Use it only when the program needs neither runtime type
  construction nor reflection execution. Omit System.Private.TypeLoader and
  System.Private.Reflection.Execution from any explicit references as well as root
  and initialization lists. With a runtime-only SDK pass CoreLib and the framework
  set separately. The compiler rejects the incompatible assemblies. It omits the
  reverse lookup tables for constructed types, methods and statics while preserving
  dispatch cells, native references, method tables and live generic dictionaries.
* OVERLAY_CODE selects `--codegenopt:LlvmMovableCode=1`. This disables switch
  jump tables and shares allocation helpers under size optimization. More bodies
  can move without embedding code addresses. Check the linked result, since a
  chain of comparisons can increase code size and execution time.

* EMBEDDED_INLINE_TYPE_CACHE requires EMBEDDED_STATIC_TYPES and a console whose type data
  is writable, which is only the DS so far. It stores the cached RuntimeType
  reference directly in each writable method table. The compiler changes the CoreLib
  accessor and table initializer together. Recompile all managed code as one image.
* OVERLAY_LITERALS selects `--codegenopt:LlvmLazyLiterals=1`, including the movable code
  settings. Use Overlay with the single-threaded, GC-disabled package host. The
  packer keeps statically referenced strings resident and moves other literals to
  checksummed UTF-16 records in banks.bin. The first use reads the record and
  allocates a permanent native object. The loader preserves identity across evictions.
  Leave noIo unset because a first use can read from storage.

To test both features, rebuild the Entities project above with
`-p:DefineConstants=OVERLAY_LITERALS` and use a separate output directory. Run

```bash
EMBEDDED_STATIC_TYPES=ON EMBEDDED_INLINE_TYPE_CACHE=ON OVERLAY_LITERALS=ON \
  bash "$smoke/compile.sh" nds "$OUT/src/bin/Release/net11.0/Entities.dll"
OVERLAY_MODE=Overlay OVERLAY_RULES="$ov/test/entities.json" bash "$smoke/link.sh" nds
```

Expect result 100 after Unicode, embedded null, type and string identity checks.
The plan's literals.saved field measures frozen bytes removed at startup. Budget
separately for the literals touched during play. Watch overlay_literal_count and
overlay_literal_bytes in the debugger. The byte counter excludes allocator overhead.
The cache grows for the program lifetime. A program that touches every literal can
consume more RAM than a resident string table. Fault 13 indicates an invalid
literal record or reentry and fault 14 indicates allocation failure.

To reduce card traffic on first use, pass `literalOrder` in the rules.
Record first-use order, using each record's 32-bit FNV-1a checksum over
the UTF-16LE bytes including the terminating zero. This changes disk order
only. A collision never merges objects. Short strings share nonmoving
allocation blocks. The reader caches up to eight 512-byte sectors.
Measure both the bytes materialized and the free native heap during play.

## Select code

Use [grouped.json](test/grouped.json) as a starting point. Use full ILC symbol names
from arm-none-eabi-nm on the input objects. Avoid broad patterns that pull in unused methods,
because selected sections are retained. The plan considers candidates before linker dead stripping.

| JSON field | Meaning |
| --- | --- |
| slots | Number of interchangeable slots, 1 through 255. |
| bytes | Uncompressed bytes per slot, a positive multiple of 32. Includes local call veneers and four bytes of offset data per entry. |
| depth | Maximum simultaneously active gated calls including recursion. Exceeding it stops execution. |
| reserve | Minimum free bytes below 0x02380000 after resident sections and the full cache. |
| banks | Required groups of methods selected by full-match Python regular expressions. Ambiguous or unmatched rules fail. An empty object allows automatic grouping only. |
| auto | Optional full-match expression for other candidates. Ineligible bodies stay resident and appear in the report. |
| weights | Optional map from full method names to nonnegative counts for packing priority. |
| clusters | Optional map from method names to positive integer group IDs. Methods in a group share automatic banks until the size limit requires a split. |
| prefetch | Optional map from anchor method names to ordered lists of target method names. |
| literalOrder | Optional ordered list of unsigned 32-bit literal checksums. Unlisted strings retain their relative order. |
| packHot | Optional boolean for mixed-size slots. Use the first automatic bank for weighted methods. |
| pagesPerSlot | Optional page count per small slot. Defaults to 1. |
| pageWeight | Maximum profile weight to pack into pages. Required when paging is enabled. |
| preload | Optional list of named banks loaded before managed startup and locked until shutdown. Each consumes a permanent slot. |
| noIo | Optional list of named phase roots. Each root and every bank it can call must be in preload. Opaque calls can require all banks. This covers overlay reads only, not game or host I/O. |
| closedCalls | Optional audited host contract for narrowing indirect edges. Defaults to false. |
| restoreOnReturn | Optional synchronous caller restoration on cache saturation. Defaults to false. |

A zero-entry plan fails. The script checks the Calico boot span and runtime high-water
address separately. NDS_RUNTIME_RESERVE adds headroom (default 16384 bytes) to the linked
host's NativeAOT window and main stack. The linker also enforces the rules file's reserve.
These are minimum bounds. Include the game's other arenas and platform requirements when
choosing the reserve. A successful link cannot bound arbitrary dynamic allocations.

If placement fails, inspect conflicts, routes and each entry's calls in plan.json. The
planner follows direct calls through resident ILC bodies. An asterisk denotes indirect
dispatch and a question mark denotes an opaque transfer. By default an unknown native
call or indirect target can reenter any bank. The planner propagates nested calls, checks a
coloring certificate and rejects a conflict it cannot place. This conservative policy can
reject valid games. A failed coloring does not establish a minimum RAM requirement.

Enable closedCalls only after verifying that all callable managed pointers, including
those passed through native code, originate in ILC address relocations or exported
symbols visible in the object set. Include every ILC partition. Native imports must
only call back through those roots. Private aliases in a host, synthetic addresses
or unlisted modules invalidate this assumption. The analysis retains the closure of
all addressable targets, including their resident callees. It never uses observed
classes to exclude unobserved implementations.

## Test synchronous restoration

Set restoreOnReturn to true and slots to 1 in a copy of entities.json or exceptions.json.
The loader uses idle slots first. If every unlocked slot has live callers, it records
the current bank and pin count in the resident activation frame. On return it reloads
that bank into exactly the same slot and verifies its checksum before exposing the
saved return address. Each nested replacement adds another restoration obligation.
Preloaded banks stay locked. The plan retains the original conflicts for inspection.
The capacity check now requires space for every locked bank and one reusable slot if
any unlocked banks exist. The depth limit remains mandatory.

This mode assumes strictly nested synchronous calls and emulated exceptions. No code,
exception walker, profiler, DMA or interrupt may read a suspended body's bytes or jump
to a suspended return address. Only gate addresses may escape. The packer excludes
methods that materialize the PC using Thumb ADR or high-register PC operations. It
cannot prove these conditions for arbitrary native code. Restoring a caller can cause
two storage reads per nested call. Measure worst-frame time before using this mode.
The overlay_restores counter counts the extra reads, which also contribute to overlay_loads.

## Record a development trace

Set OVERLAY_TRACE_ENTRIES=8192 during an Overlay link to reserve 32 KiB of event storage.
Leave it unset for production. Capture a raw 4 MiB main RAM dump after a completed set of
calls using an emulator and retain the matching banks directory. Then run

```bash
python3 "$ov/planner.py" --target nds profile --out "$OUT/banks" capture.ram
OVERLAY_RULES="$OUT/banks/profile.json" OVERLAY_MODE=Overlay bash "$smoke/link.sh" nds
```

The decoder checks layout identity and balanced returns. A truncated trace is rejected.
events.json records gate order, enter or exit and cache misses. profile.json adds entry
counts to the same rules. Profiles only influence placement. They cannot exclude possible
targets. Counters do not measure storage latency.

## Implementation boundary

The packager redirects global Thumb function symbols to four-byte resident Thumb gates.
Every 510 gates share a bridge to the ARM wrapper. The wrapper computes the ordinal from
the gate PC. Only bank boundaries stay resident. The per-method offsets travel in the
checksummed bank and the runtime checks them before branching.
Use the profile command on a complete trace of a representative action.
Compare the distinct bank size in `working-set.json` with cache capacity.
The report counts gate misses. Use differences in `overlay_bytes` and
`overlay_restore_bytes` for actual transfer sizes, including nested returns.
`overlay_install_ticks` includes `overlay_read_ticks` and `overlay_verify_ticks`.
All counters are unsigned and wrap. Subtract before converting ticks to seconds.

Use the same cluster ID for methods that execute together. Named rules and
the large hot bank take precedence. Unrelated methods cannot fill a cluster's
unused space. Missing names are ignored, so check the new plan after a rebuild.
Keep the rules only if both transitions and steady workloads improve.

A gate saves the caller's return address in a bounded activation stack. It restores the
original stack arguments, calls the pinned Thumb body and returns through resident cleanup.
External Thumb calls use PC-relative calls to local absolute-address veneers, so a body
can occupy any aligned slot. The linker resolves resident addresses and TLS offsets.
The packer checks gate identity, payload sizes and instruction bytes outside literal relocations.
The loader checks payload bounds and checksums, flushes data cache, invalidates instruction
cache and selects an unpinned, unlocked slot in the requested size class.
In paged caches, the loader biases age toward pages and smaller banks to
avoid expensive reloads during bursts of calls. It checks at most one pass
over the class before falling back to nested restoration when enabled.
When a paged layout has at most 65,535 banks and entries, a 256-entry
DTCM cache remembers gate targets. Hits require both an exact entry match
and the original bank in that slot. Replacements return to normal lookup.
Nested calls track how much of a suspended bank they overwrite, including
deeper calls. On return the loader reads that prefix and validates the
checksum of the complete bank before resuming execution.

Use trusted compiler-generated ARMv5TE Thumb objects, soft float, emulated exceptions and
one ARM9 execution context. Keep storage, interrupts, GC, scheduling, constructors needed
by the loader and native callbacks resident. Audit these restrictions in the host.
The tool cannot prove arbitrary native callback contracts, inline assembly, escaped pointers,
hidden suspended stacks or every indirect target. Native unwinding, longjmp over a gate,
concurrent bank access and overlay calls inside IRQs are unsupported. The runtime checks
the CPU mode and owning thread and rejects loader reentry. A stopped loader leaves
overlay_fault in RAM.

| Fault | Cause |
| --- | --- |
| 1 | No unprotected victim |
| 2 or 3 | Storage failure or checksum mismatch |
| 4 or 5 | Wrong context, reentry, exhausted activation capacity or bad entry |
| 6 through 8 | Invalid bank, entry offset or cache mapping |
| 9 through 11 | Unbalanced exit, invalid pin or preload during an activation |
| 12 or 13 | Invalid installation or inconsistent caller restoration |

This is a package-link experiment. It does not yet include the complete ILC provenance
analysis, per-phase no-I/O proof, independent native control-flow verifier, emergency
stack or bounded storage timeout in the design. Test storage latency and cache coherency
on original hardware before relying on frame deadlines.
