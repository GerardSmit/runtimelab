# GameLoop on Nintendo DS and Old 3DS

This headless shooter simulates pursuit, projectile spawns, tile collisions, level changes every 120 ticks and a draw list. DS runs 256 sprites and eight spawns per tick. Old 3DS runs 1,024 sprites and 32 spawns. A checksum covers collisions and draw commands. All five modes must agree on each device. There is no renderer, audio, file streaming or frame pacing.

## Reproduce

Use the [package smoke prerequisites](../../README.md#build). Run from the repository root with ILC and a matching SDK. For DS use the min profile. Set `NAOT_EMBEDDED_GC_SOH_SIZE_KB` when **building the native DS SDK** to change its 512 KiB initial small-object segment. Relink after changing the SDK or the host budget.

```bash
target=nds  # or horizon
smoke=eng/embedded/package-smoke
game=$smoke/tests/GameLoop
export OUT="$PWD/artifacts/package-smoke/game-$target"
dotnet build "$game/GameLoop.csproj" -c Release \
    -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false \
    --artifacts-path artifacts/package-smoke
bash "$smoke/compile.sh" "$target" artifacts/package-smoke/bin/GameLoop/release/GameLoop.dll
GAME_LOOP=ON GAME_FRAMES=12000 bash "$smoke/link.sh" "$target"
```

Run `app.nds` in melonDS or `app.3dsx` with Citra in Old 3DS mode. Wait for PackageSmoke 100. Remove any stale game.bin before starting. Check the emulator log for faults even on success. The decoder also checks a sibling emu.log if available. On DS capture the 4 MiB main RAM starting at 0x02000000 before reset. On 3DS read game.bin from the emulated SD root.

```bash
python3 "$game/read-results.py" --map "$OUT/app.map" ram > ds.csv
python3 "$game/read-results.py" game.bin > ctr.csv
```

The default run is 1,200 ticks per mode. The maximum is 60,000 to keep allocation counters in range. For the original host budgets pass `GAME_WINDOW_KB=1024` on DS or `GAME_HEAP_KB=12288 GAME_LINEAR_KB=4096 GAME_STACK_KB=256 GAME_VRAM=OFF` on 3DS at link time.

## Instruction selection

The timing table below predates the GC probe and hot-method changes. For the new comparison, build the same GameLoop source with each compiler. The level loader, tick and benchmark driver use `MethodImplOptions.AggressiveOptimization`. The console backend honors this hint on DS and 3DS. DS selects ARM for these methods in a Thumb build. Ordinary methods retain the size-oriented defaults.

| Mode 3, 12,000 ticks | Previous compiler | GC probe only | Final compiler | Worst tick before / after |
|---|---:|---:|---:|---:|
| DS | 17,634 ms | 14,306 ms | 10,751 ms | 6 / 3 ms |
| Old 3DS | 8,178 ms | 7,983 ms | 7,813 ms | 2 / 1 ms |

Mode 4 with scratch allocations took 20,593 / 13,896 ms before and after on DS, and 9,852 / 9,487 ms on 3DS. Gen 0 counts stayed at 1,499 and 2,399 respectively. Both emulators completed all five modes with matching checksums. The DS image stayed at 762,880 bytes. The 3DS image shrank from 1,158,432 to 1,154,408 bytes. Timings are single guest-clock measurements. A faster simulation does not establish a hardware frame rate.

## Original emulator results

Each row covers 12,000 ticks with standard object headers. Checksums were 1925331523 on DS and 2021496267 on 3DS across all successful profiles. The following runs use the GameLoop host defaults.

| Mode | DS allocated bytes | DS gen 0 | DS worst ms | 3DS allocated bytes | 3DS gen 0 | 3DS worst ms |
|---|---:|---:|---:|---:|---:|---:|
| 0. New sprites, draw list and level arrays | 17,194,800 | 36 | 30 | 68,344,000 | 179 | 12 |
| 1. Reuse draw list | 4,762,800 | 16 | 29 | 19,048,000 | 29 | 12 |
| 2. Also use four-byte bodies and reuse level storage | 0 | 0 | 25 | 0 | 0 | 10 |
| 3. Also fill only the reachable level data | 0 | 0 | 6 | 0 | 0 | 2 |
| 4. Add scratch churn, a pinned 16 KiB buffer and a 90 KiB array | 98,448,000 | 1,499 | 6 | 393,360,000 | 2,399 | 2 |

Mode 3 cut estimated post-collection managed bytes from 87,544 to 36,452 on DS and from 179,176 to 49,860 on 3DS. Total loop time fell from 20,653 to 17,634 ms and from 9,799 to 8,178 ms respectively. Mode 2 still exceeded 16 ms at all 100 DS level transitions. Mode 3 eliminated these overruns. Mode 4 checks both retained buffers after a final collection.

### DS memory tradeoff

The DS backs the whole window at startup. Reserve room separately for the loaded program, stacks and native heap. The SDK default window remains 1,536 KiB. GameLoop overrides it with `GAME_WINDOW_KB`. The table shows the initial SOH size and the host window in KiB. LOH and POH are 128 KiB each.

| SOH | Window | Mode 3 ms | Stress gen 0 / 1 / 2 | Stress total ms | Worst tick with GC, ms |
|---:|---:|---:|---:|---:|---:|
| 512 | 1024 | 17635 | 1499 / 0 / 0 | 20593 | 3 |
| 512 | 896 | 17634 | 1499 / 0 / 0 | 20593 | 3 |
| 256 | 640 | 17635 | 2997 / 0 / 0 | 21552 | 3 |
| 128 | 512 | 17636 | 5988 / 2 / 1 | 23534 | 7 |

For predictable low churn try 256/640 first. The smallest clean run was 128/512. A 496 KiB window logged a power-off despite returning 100. These tight budgets cannot accommodate an additional 256 KiB growth segment. Use a larger window for a growing live set. Separate 32-bit host relocation and growth tests passed with both reduced segment sizes and the full 1,536 KiB window.

### Old 3DS memory tradeoff

GameLoop uses a 512 KiB native heap, 32 KiB linear heap, 64 KiB main stack and RGB565 framebuffers in VRAM. Mode 3 sampled process commit fell from 19,283,968 to 2,867,200 bytes. Across all five modes the highest sample fell from 22,466,560 to 6,049,792 bytes. VRAM still consumes graphics memory. The managed window maps pages on demand, so its address range is not RAM consumption.

A tighter 448/16/64 KiB configuration passed at 2,785,280 bytes in mode 3. A 384 KiB native heap caused an unmapped read. Keep margin for native libraries and increase linear memory for GPU resources.

## Reading the counters

Setup and explicit collections before and after each mode are excluded from gameplay allocation and GC counts. Allocations cover the current thread. Generation counts overlap. Live bytes use GC.GetTotalMemory after collection with game state rooted. Heap samples occur every 16 ticks and commit samples every 64, so short peaks can be missed. The DS process counter is unavailable and recorded as zero. Its platform counter reports window commit. Timing uses the emulator clock at millisecond resolution. Worst GC ticks include game work and do not isolate pause duration. Validate on hardware with the real asset set before shipping.
