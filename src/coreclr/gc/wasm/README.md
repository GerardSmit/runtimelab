# Experimental NativeAOT Wasm collector

Single-threaded wasm32 apps use the workstation GC by default. This directory holds an experimental nonmoving, generational mark-and-sweep collector for them. It is not part of the runtime library, so apps that don't ask for it don't contain any of its code.

## Using it

Set this property in the app's project:

```xml
<PropertyGroup>
  <WasmGCMarkSweep>true</WasmGCMarkSweep>
</PropertyGroup>
```

The property links `libWasmGC.o` into the app, or on WASI `libWasmGCSimd.o` when `WasmEnableSIMD` is `true`. The browser runtime is always built with SIMD, so its one object has the SIMD scans. The object's `CreateGCHeap` replaces the runtime's weak one in [gcee.cpp](../gcee.cpp). The property also adds the runtime option `System.GC.WasmMarkSweep=true`, which makes the app pick the collector at startup. In such an app, `DOTNET_GCWasmMarkSweep=0` in the guest environment (or the runtime option set to `false`) keeps the workstation collector. Without the property the switch does nothing. Threaded builds (`WasmEnableThreads`) cannot use the property.

The workstation collector is also kept when the app sets an explicit heap hard limit, a segment, region or budget size, or another tuning option that only the workstation collector honours. `UseWasmMarkSweep` in [wasmgc.cpp](wasmgc.cpp) has the full list. Heap verification (`DOTNET_HeapVerify=1`) and GC stress work with both collectors. The Server GC setting (which the Blazor SDK turns on) is ignored, as there is no server GC on single-threaded Wasm.

Check which collector is active from managed code:

```csharp
bool active = GC.GetConfigurationVariables().TryGetValue("WasmMarkSweep", out var value)
              && value is true;
```

## Low latency

The default mode is `Batch`. To opt in for a latency-sensitive operation, save and restore the current mode.

```csharp
var saved = GCSettings.LatencyMode;
try
{
    GCSettings.LatencyMode = GCLatencyMode.LowLatency;
    ProcessRequests();
}
finally
{
    GCSettings.LatencyMode = saved;
}
```

The types are in `System.Runtime`. To start in this mode, set `DOTNET_GCLatencyMode=2` in the guest environment of an app built with `WasmGCMarkSweep=true`. Startup values 0 and 1 select `Batch` and `Interactive`. Unsupported startup settings retain the workstation collector.

`LowLatency` changes the choice of generation at the next automatic collection. A young collection must walk blocks containing both old and new objects. When allocations have made most of the heap mixed and these blocks cover more than twice the last live size, it can be cheaper to trace the reachable objects in a full collection. A full collection also reclaims large and pinned objects when allocations directly into Gen2 have consumed over half the allocation budget.

`Batch` and `Interactive` use the ordinary policy. Explicit collections keep their requested generation. A no-GC region preserves the previous mode and rejects changes. As on workstation GC without background collection, setting `SustainedLowLatency` at run time leaves the current mode unchanged.

### Frame budgets

The runtime cannot infer when a game finishes a frame. In a single-threaded app built with `WasmGCMarkSweep=true`, select `LowLatency` and call the following import once at the end of the outer managed update. Use a normal P/Invoke so the collector can walk the shadow stack.

```csharp
[System.Runtime.InteropServices.DllImport("*", EntryPoint = "WasmGCFrame")]
private static extern int WasmGCFrame(int budgetMicroseconds);

private static void Update()
{
    Simulate();
    WasmGCFrame(500); // Allow 0.5 ms. The caller can vary this each frame.
}
```

Pass the time remaining in the frame, capped at the amount the game can spare. Each call grants a fresh budget. A zero or negative budget skips work. The result is 0 for no work, 1 for a collection with more work pending, or 2 for a completed collection. The hook does nothing in other modes, in a no-GC region or when the linked app selects workstation GC at startup.

* The hook starts work at seven eighths of the allocation budget. The [frame collector](wasmgcframe.inl) visits remembered edges and traces the live graph across calls. It saves the position in large arrays and sweeps whole blocks. A work limit also yields on hosts whose clock stays fixed during guest execution.
* While marking, the write barrier distinguishes new stores from previously dirty cards. Full passes also track references to old objects. The final pause rescans changed edges, roots and handles and processes dependent handles, weak references and finalization together. Each sweep slice makes reclaimed space available immediately. New allocations cannot reuse an unswept block.
* The time budget is a soft target. Root scans, the last tracing pass, individual blocks, finalizer code and heap verification can overrun it. A graph changing on every frame can cost more to rescan than a single synchronous trace. Measure update tails, total CPU cost and memory together with the [frame benchmark](../../../../samples/WasmGCFrameBench/README.md).
* Without calls the ordinary allocation path still collects synchronously. An active cycle has up to half an additional allocation budget before that fallback. Allocation failure and explicit collections can interrupt it sooner. The collector discards a speculative mark or finishes a committed sweep first. Use `GC.Collect()` during a loading screen to force a synchronous full collection.
* `GC.CollectionCount` advances at the final root scan. `GC.GetGCMemoryInfo()` publishes a new snapshot when sweeping finishes. Pause time for a completed cycle sums the slices and excludes the intervening game updates.

### Optional background worker

The worker is an experiment for single-threaded WASI Preview 1 executables and reactors. Build the WASI NativeAOT SDK and its native libraries in a fresh output directory with `-p:WasmGCBackgroundWorker=true -p:WasmEnableThreads=false`. This passes `-DCLR_CMAKE_WASM_GC_BACKGROUND_WORKER=ON` to both native builds. Use a separate SDK for ordinary private-memory builds. The worker SDK uses atomics and bulk memory throughout, with the shared-memory libc and the Preview 1 networking stubs at link time.

Use the following settings in the application and select `LowLatency` at runtime. Keep calling `WasmGCFrame` once per update. The managed program still has one mutator.

```xml
<PropertyGroup>
  <WasmGCMarkSweep>true</WasmGCMarkSweep>
  <WasmGCBackgroundWorker>true</WasmGCBackgroundWorker>
  <WasmEnableThreads>false</WasmEnableThreads>
</PropertyGroup>
```

Publish the matching application, `WasmGCWorker.mjs` and `WasmGCWorker.wasm` together. The JS host must explicitly start the helper while the application is parked. See the [Node runner](../../../../samples/WasmGCFrameBench/run.mjs) for an executable example. A browser host needs a WASI adapter, cross-origin isolation and a dedicated worker for the application because synchronous interruptions can require a blocking wait.

```js
import { startGCWorker } from "./WasmGCWorker.mjs";

// instance is the application and helperModule is the compiled WasmGCWorker.wasm.
const gc = await startGCWorker(instance.exports, helperModule);
try {
    await runApplication(instance);
} finally {
    await gc.stop();
    console.log(gc.stats());
}
```

* The helper has its own stack and imports only the application's shared memory. It never enters the runtime, allocates managed objects or executes finalizers. Leaving it detached uses the existing incremental collector in the same shared-memory application.
* The application scans roots and seals existing blocks for a full mark. It copies the block directory so new allocations can grow the heap. The helper treats atomic reference loads as candidates and validates exact object starts before dereferencing them. Racing bulk writes may retain an extra object until the next collection. The application rescans dirty cards, roots and handles before committing. Interop must use managed stores or the runtime's write barriers when changing managed references.
* A second job prepares ages and reusable ranges for eligible blocks. Only the application writes free objects and publishes allocation lists. Pinned, dedicated, densely packed and overflow blocks can take the ordinary sweep path. Nursery collections and heaps with less than 128 KiB of live data stay local.
* Frame polls do not wait. If half of the extra allocation headroom is spent while a job is still queued, the application takes it back and resumes incremental slices. A forced collection or allocation failure must wait for an already running job to return ownership. Failure to return ownership is fatal. Call `stop()` with the application parked before tearing down the host.
* Measure both the shared-memory overhead and the cost of the helper. Small graphs, frequent mutation or a busy host can make this slower. The [benchmark](../../../../samples/WasmGCFrameBench/README.md) includes controls for both.

## Heap and collection

* [Allocation](wasmgcalloc.inl) uses 64 KiB blocks from the C allocator, in the same linear memory as the program. Objects bigger than half a block's payload (about 30 KiB) get an allocation of their own, whose header records the age and mark of its one object.
* Objects of at least 85,000 bytes (`LARGE_OBJECT_SIZE`) and pinned allocations (`GC.AllocateArray(..., pinned: true)`) start in Gen2, like on the large and pinned object heaps of the workstation collector. Smaller objects start in Gen0, including those with an allocation of their own.
* Allocation contexts come from free runs of a block. A context grows by up to 24 KiB at a time inside its run through the allocation slow path. When the next object doesn't fit, the rest of the run goes back to the free lists, or counts as unusable if it is shorter than 512 bytes.
* A flat directory maps each 32 KiB interval of linear memory to the block containing its last byte. The conservative scan of the shadow stack uses it, together with a lazily built index of object starts, to find the object an address points into. Addresses of free space, block headers and freed blocks are ignored.
* Sweep merges adjacent holes and sorts free runs into size classes within each block. Global lists link blocks with space in each class. The allocator prefers empty blocks, so a young collection rarely has to look at blocks of old objects.
* [Root scanning](wasmgcscan.inl) uses the runtime's stack, handle and finalizer interfaces. The marker follows one edge directly and records other pending work in the block's live bitmap, so it needs no traversal stack. Objects keep their addresses through every collection.
* Reference arrays of at least 1 KiB are traced one run of equal references at a time. The [scans](wasmgcslots.inl) compare two wasm32 pointers per 64-bit load, or four per 128-bit load in `libWasmGCSimd.o`.

### Generations

* Each object has an age (Gen0, Gen1 or Gen2), stored two bits per minimum object size in its block. Survivors of the collected generations become one generation older. Explicit collections always promote. An automatic nursery collection can keep a small set of survivors in Gen0 for up to sixteen collections, to give short-lived objects another chance to die.
* Once Gen2 holds at least 256 KiB, the write barrier marks a card (one byte per 1 KiB of linear memory) for stores of references to Gen0 objects. Gen0 objects only live in blocks that allocation contexts or Gen0 allocations used since the last promoting collection. The collector publishes the address range of those blocks as the barrier's ephemeral range and widens it when allocation starts in another block. Stores of references to any other block don't mark a card. Bulk copies mark the cards of the whole range.
* A nursery collection scans the dirty cards of older blocks instead of tracing the mature graph. A Gen1 collection scans all Gen2 objects that contain references.
* The handle tables and the finalization queue are aged with the objects, like on the workstation heap. A nursery collection only scans the handles and queue entries that can refer to the generations it collects.

### Memory and fragmentation

The collector never moves objects. This has the following consequences:

* Linear memory never shrinks; WebAssembly has no way to return it. The C allocator reuses freed memory for later blocks and for other native allocations.
* After a collection the collector keeps empty blocks worth up to 1.125 times the allocation budget (3 to 5 MiB, or the live size when that is bigger) for the next allocations, and hands the rest back to the C allocator. A collection caused by an object with its own allocation hands back every empty block before retrying.
* Fragmentation is bounded only by reuse: a hole can only take objects that fit into it. A block with a single live object stays allocated. Each object with its own allocation takes at least 32 KiB plus the C allocator's overhead.
* The directory and the card table grow with the highest block address and don't shrink. The card table is at most 4 MiB.

The fragmentation soak in [WasmGCMarkSweepTests](../../../tests/nativeaot/SmokeTests/HelloWasm/WasmGCMarkSweepTests.cs) keeps a changing set of mixed-size objects alive and checks that committed memory and linear memory stay within a multiple of the live data; it prints the peak and final numbers.

### No-GC regions

`GC.TryStartNoGCRegion` creates the blocks for the small-object budget before it returns, with room for the space that partly used blocks can waste. In the region, objects up to a block's payload are allocated in those blocks. The large-object budget (the `lohSize`, or the whole size when it isn't given) is reserved from the C allocator and handed back right before each large allocation, which then uses that memory. Objects between a block's payload (about 61 KiB) and 85,000 bytes count against the small-object budget but need an allocation of their own; they also take it from the reserve while it lasts, and from the C allocator after that. Exceeding either budget ends the region with a collection, as on the workstation heap.

## Scope

This is an experimental, single-mutator collector. The application thread owns heap growth, card-table resizing and all runtime callbacks. Only the explicitly enabled worker can trace and plan sweeps concurrently.

* `RegisterForFullGCNotification` works, but the waits can't block on a single thread. They return at once: `Succeeded` when a full collection is near or has happened, otherwise `Timeout`.
* `GCSettings.LargeObjectHeapCompactionMode` keeps its value, but objects never move.
* `RefreshMemoryLimit` refreshes the physical memory limit. Setting a hard limit at run time is not supported and fails.
* A callback registered with `GC.RegisterNoGCRegionCallback` runs on the finalizer, as on the workstation heap.
* TODO-LLVM: diagnostic heap walks report every block as Gen2.

## Tests

The HelloWasm smoke tests build the collector into these apps:

* [WasmGCTracing](../../../tests/nativeaot/SmokeTests/HelloWasm/WasmGCTracing.cs) covers selection, the card barriers, handles, bitmap boundaries, packed cycles, exact fits, reference runs, interior roots and alignment. `WasmGCTracing.Simd` runs it with the SIMD scans and heap verification.
* [WasmGCMarkSweepTests](../../../tests/nativeaot/SmokeTests/HelloWasm/WasmGCMarkSweepTests.cs) covers the `GC.Collect` modes, latency mode changes, automatic generation selection, generations, finalization and resurrection, `GetGCMemoryInfo`, pinned handles, large and pinned objects, stale conservative roots, no-GC regions, the API contract and the fragmentation soak. `WasmGCMarkSweepTests.Stress` runs it with GC stress and heap verification.
* `WasmGCSegments.MarkSweep` covers startup, no-GC regions and block reuse; `NoGCRegionCallback.MarkSweep` the no-GC region callback; `ExceptionHandlingTests.OutOfMemory.MarkSweep` runs out of linear memory.
