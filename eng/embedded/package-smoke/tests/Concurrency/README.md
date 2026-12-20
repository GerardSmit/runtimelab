# Console async, threads and GC

Follow the [package smoke prerequisites](../../README.md). Keep ILC, runtime and
framework assemblies identical across builds. The switch changes application async lowering.

~~~bash
sm=eng/embedded/package-smoke
test=$sm/tests/Concurrency
target=horizon
mode=off
export OUT="$PWD/artifacts/concurrency/$target/$mode"
dotnet build "$test/Concurrency.csproj" -c Release --artifacts-path "$OUT/managed" -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false -p:RuntimeAsync=$mode
bash "$sm/compile.sh" "$target" "$OUT/managed/bin/Concurrency/release/Concurrency.dll"
CONCURRENCY=ON bash "$sm/link.sh" "$target"
~~~

Repeat with mode=on for .NET 11 runtime async. For separate workloads change OUT and
add either -p:Stress=true or -p:Scenes=true to dotnet build. The DS benchmark host requests a
1536 KiB window. Rebuild the SDK when changing native options.

Require final PackageSmoke 100 or smoke_result == 100. Intermediate stages mark progress.
For debugger captures, benchmarkRows holds 16 rows of eight native-endian signed 32-bit
integers. Export populated rows with a bench, prefix. For DS dump main RAM from
0x02000000 and keep the matching ELF and llvm-nm on PATH.

~~~bash
python3 "$test/report.py" async console.log
python3 "$test/report.py" scenes concurrency.csv
python3 "$test/report.py" stress main.ram --elf "$OUT/app.elf"
python3 "$test/report.py" stress console.log --cores 2
~~~

* Async warms up each case and collects before measuring elapsed ms, process-wide
  allocated bytes, gen 0 collections, pause microseconds and final managed heap.
  Per-operation numbers include gates and worker startup. Fanout shares a gate.
  Frames yields every 32 iterations.
* Stress starts four threads and checks 100,000 increments at both widths, 392 locked
  updates, object survival across collections and recursive exception handling.
  Row 0 records processors, observed logical CPU mask, ms, count, collections,
  locks and heap delta. Row 1 records additional threads, final count, total ms,
  sampled native bytes, collections, sampled shadow bytes and heap delta.
  DS samples at GC polls are lower bounds. Zero elsewhere means unmeasured.
  Codes 10 through 14 indicate join, worker correctness, short-lived threads,
  nested task timeout and task results respectively.
* Scenes runs 1,200 frames with 1,000 actors, 128 particle slots and 20 asynchronous
  scene loads with background path calculations. Rows 0 and 1 compare new and reused
  scratch buffers. Their last column reports peak managed heap sampled every 16 frames.
  Rows 2 and 3 record p99 and worst frame ms in columns 4 and 5. The reusable
  buffer is allocated before timing. Expected hash is 864553666.

## SDK controls

NAOT_EMBEDDED_THREAD_STACK_SIZE_KB sets the System.Native worker default.
Explicit native sizes take precedence. NAOT_EMBEDDED_SHADOW_STACK_SIZE_KB
caps the shadow allocation independently, including the main thread. By default
it follows the native allocation. DS workers default to 16 KiB. On DS
NAOT_EMBEDDED_THREADPOOL_MIN and NAOT_EMBEDDED_THREADPOOL_MAX both default to 1.
The SDK records these in embedded-threads.txt for compile.sh. Avoid blocking
a sole worker on queued work.

NAOT_EMBEDDED_MULTICORE=ON is experimental for Wii U and 3DS. Keep it disabled
for production. New 3DS needs access to application core 2 and successful barrier
probes. A failed probe leaves managed execution on core 0. Check the observed
mask even on Vita. Wii U assigns attached threads to cores 1, 2 and 0 in rotation.
The benchmark samples where they run without setting affinity.

## Wii U regression runs

Use a recent Linux x64 build of Cemu with OSReport logging. The tested upstream
revision was [2a7f632d](https://github.com/cemu-project/Cemu/commit/2a7f632d26fb1e3d02a07d6a8055c1bb2a391c13).
The runner uses a fresh temporary profile and requires both the final host status
and the expected benchmark rows. With --cores 3 it also requires the multicore
recompiler and samples from all three CPUs. Omit xvfb-run on a graphical desktop.

~~~bash
# After compiling a Stress build for wiiu with a multicore SDK
WIIU_HEADLESS=ON CONCURRENCY=ON bash "$sm/link.sh" wiiu
xvfb-run -a python3 "$test/run-cemu.py" stress "$OUT/app.rpx" --cemu /path/to/Cemu --cores 3
~~~

For a single-core SDK omit --cores 3. Use async for both async builds and
scenes for the game workload. For the shared package smoke test, link with
WIIU_HEADLESS=ON alone and use package. The headless host skips WHB graphics
initialization and leaves results available through OSReport.

The Cemu 2.6 x64 recompiler lost increments, timed out or crashed on images
that passed under its interpreter and the newer recompiler. The runner
defaults to the interpreter on 2.6. Use --recompiler to reproduce failures.
Interpreter runs do not establish parallelism.

Rebuild from C# with compile.sh when changing target flags. A stale Wii U
object used crnand in LowLevelLifoSemaphore.HasWaitersToWake while queuing
the first Task.Yield continuation. Cemu 2.6 did not implement that instruction.
Set CEMU_26=ON when linking to check all ILC objects and the linked image
for crnand. The package run checks
stages 5 through 9 and the final status to verify that async work resumed.

A separate intermittent stall also affected newer builds. A captured worker
was still in WUT's timed condition wait for a one-millisecond sleep after
other workers exited. The Wii U PAL now uses a latched event for timed
monitor and futex waits. The test exercises this path 392 times per run.

## Emulator observations

Single runs with .NET 11 and LLVM 22. Timings use guest clocks and depend on
emulator scheduling. These measurements cannot establish hardware performance.

| Workload | DS off / on | 3DS off / on |
|---|---:|---:|
| Async package bytes | 1,014,784 / 1,012,736 | 1,512,968 / 1,510,412 |
| Completed Task bytes/call | 40 / 40 | 40 / 40 |
| Completed ValueTask total bytes for 100k calls | 40 / 40 | 40 / 40 |
| Single suspension bytes/op | 109.7 / 189.4 | 108 / 148 |
| Ten nested awaits bytes/op | 672.8 / 516.4 | 652 / 476 |
| Nested workload ms | 2,930 / 1,615 | 231 / 128 |
| Frame loop ms | 400 / 219 | 60 / 37 |

DS stress passed at native/shadow sizes of 16/16, 16/8, 8/8 and 8/4 KiB
in 638-642 ms. The smallest saves 20 KiB per default worker.
Samples reached 984 native and 576 shadow bytes. Keep larger defaults for
unmeasured call paths. In the DS scene test, reusing 2 KiB cut allocations
from 2,819,956 to 331,172 bytes and pauses from 28,729 to 2,786 microseconds.
With fresh buffers, reducing the SOH from 512 to 128 KiB cut sampled heap
from 542,444 to 338,524 bytes but raised collections from 8 to 11 and total
pauses from 28.7 to 46.6 ms. On 3DS reuse reduced allocations from
2,819,524 to 330,560 bytes and collections from seven to zero.

melonDS, Citra, PPSSPP, Vita3K and Dolphin (Wii and GameCube) completed all
four builds. Citra only exercised the fallback. Vita3K reported three processors
and sampled just one. The updated Wii U runtime passed both async builds,
thread stress, the scene workload and the shared package smoke test under
Cemu 2a7f632d with single-core and multicore SDKs. Hardware remains unverified.
