# Bounded code overlays for NativeAOT-LLVM embedded targets

See [Build and test code overlays](README.md) for the experimental package linker.
It implements interchangeable slots with position-independent bodies. The planner, the
slot cache and the literal streaming are shared by the embedded targets. Each console
supplies a backend for its CPU gate, call relocation, storage and memory map. The
Nintendo DS (ARM9, Thumb bodies, NitroFS storage) is the first backend, and the
examples below use it. The architecture and acceptance criteria below are design goals,
including the proposed MSBuild options.

## Decision

Keep a normal static build when it fits. Run a mandatory budget check at publish time for a console with overlays. On overflow, report the costs and offer an overlay plan. Require explicit opt-in to streaming, since it adds storage dependencies and latency. In overlay mode, have the compiler and linker assign code to fixed RAM addresses and prove that simultaneously active code occupies disjoint space. Have the runtime load the requested destination on entry. Start with one synchronous execution context and resident interrupts.

The invariant is simple. Every instruction pointer, including a return address or pending exception handler, must still name the same code when it is used. Object lifetime, class names and observed branch frequencies cannot establish this invariant.

On the DS, the [DS hardware overview](https://classic.copetti.org/writings/consoles/nintendo-ds/) and [BlocksDS overlay comparison](https://blocksds.skylyrac.net/docs/internal/dynamic_libraries/) explain the shared RAM and fixed-address constraints. Target the ARM946E-S (ARMv5TE, ARM or Thumb). The ARM7TDMI service image is a separate ARMv4T build. Count its shared RAM reservations, never add its instruction count to the ARM9 code bank.

## What an accepted build guarantees

An accepted layout guarantees that a legal overlay request never needs to evict a live activation. This holds for every input allowed by the verified program and host contract, including inputs absent from profiling. It does not guarantee completion of arbitrary C#, successful storage I/O, adequate heap, finite recursion or a frame rate. The implementation must distinguish four outcomes.

| Outcome | Required behavior |
| --- | --- |
| Proven layout | Publish only after independent verification against the final binaries. |
| Unknown behavior | Expand to a sound superset, force a verified resident closure or reject publishing at the first unclassified boundary. A resident trampoline alone cannot contain an unknown call. |
| Resource limit | Enforce declared limits before a write, increment or stack adjustment. Provide a resident failure path with reserved emergency stack. Reject a configuration if the host cannot enforce a required bound. |
| Broken invariant or storage failure | Fail closed before entering the requested body. Record the first fault in preallocated storage. Never spin waiting for a pinned caller to return. |

The trusted base includes the compiler, verifier, SDK, host contracts and audited native code. Arbitrary writes from unsafe code, assembly, DMA or another CPU can defeat this guarantee. Require declared bounded memory and callback effects for such paths. Reject unverifiable interactions with the overlay arena or loader. A checksum detects accidental damage. This design assumes a trusted game package.

### How to verify a layout

A bank is a set of linked bodies loaded together. Its slot is a physical address interval. Track activations of banks, independently of object identity and the number of instances. Treat every managed and native entry, generated stub, initialization path, implicit callback, cleanup and exception edge as part of the execution model.

1. Compute possible suspended callers at every entry. Propagate through resident code and all synchronous callbacks until no set grows. Begin a fresh chain only at a verified empty-stack dispatch boundary. For asynchronous APIs include inline completion unless explicitly excluded by a verified scheduler. Also propagate any coexisting phase reservations.
2. For every reachable request for bank B, add a conflict between B and each different possibly live bank A. Keep a witness path and its uncertainty. In particular a filter in an outer frame can run while younger frames are still pinned. Model filter invocation from the throw site before unwinding. If precise edges are unavailable, conservatively retain the whole protected chain through all reachable handlers and their callees.
3. For each fixed assignment verify that conflicting banks have disjoint physical slots, every bank fits, and all external references enter through verified gates. Check the cross-bank edge list against emitted machine code, relocations and compiler call-site records. Block publication for missing records, unclassified indirect transfers, inline assembly with undeclared effects or unverified link-time rewrites.
4. Prove the initial state by validating the boot image and empty slot table. On each entry a live instance of B is reused, or no different live bank can occupy B's slot by step 3. Pin before transfer. On exit remove only the corresponding activation after its final use. The induction fails if a wrapper can be bypassed, a continuation hides a saved PC or a nonlocal exit skips cleanup. Those cases require rejection until verified.

An over-approximation can reject a safe program. Label a conservative conflict separately from a demonstrated execution. A clique in the conservative conflict graph requires distinct fixed slots under that model, even if no single execution visits the entire clique. Do not report its weight as measured peak execution.

## Budget contract

Make the host provide a versioned memory layout with physical ranges, alias information, owner and lifetime. Use the actual linker script, ARM7 reservation, boot layout and packaged ELF files. Reject missing or overlapping reservations. Count a mirrored physical byte once. Give TCM and video RAM their own checks. Never assume they extend general main RAM.

Check all of these independently.

1. The initial ARM9 copy, including padding and initialized data, fits the boot region. The [smoke linker](../package-smoke/Smoke.targets) uses 0x02004000 through 0x022c0000 exclusive, or 2,867,200 bytes. That is a host profile.
2. Every runtime allocation range fits its allowed physical region at boot and during play. Reserve native and managed stacks including shadow stacks, a bounded heap, GC bookkeeping, engine and asset arenas, communication buffers, loader scratch, directory, entry stubs, metadata, resident code and data, zero-fill, overlay slots and margin. Include temporary source and destination when copying or decompressing. Charge overlapping lifetimes together.
3. Each packed payload fits its slot after final linking, including alignment, branch veneers, literals, jump tables and local read-only data. Count uncompressed bytes in RAM. Verify storage offsets, lengths and the final package size separately.
4. Production publishing requires a successful final link and validated package. A map from a failed link is a sizing estimate only.

Report instruction bytes separately where ARM mapping symbols and disassembly allow it. Mark unclassified bytes explicitly. Use actual occupied spans for the limit. Multiplying a method count by an instruction size loses Thumb encodings, constants and padding. Use bytes in diagnostics, KiB and MiB for display.

For an illustrative 4,096 KiB main RAM plan, reserve 256 KiB for platform and stacks, 1,024 KiB for heap, 512 KiB for engine buffers, 1,536 KiB for resident code and data including stubs, 128 KiB for scratch and margin, and 640 KiB for overlays. These are example disjoint allocations. The linker must also check their actual addresses. A 640 KiB allocation split across holes cannot hold a contiguous 640 KiB payload.

Enforce heap ceilings and stack guards at runtime. Never expand a slot by taking memory from the heap.

## Scene changes and nesting

Consider a resident loop calling IScene.Tick on a field or battle object. A virtual slot holds a permanent entry address for each implementation. Dispatch selects the concrete function at runtime. A call to Battle.Tick loads its bank on a miss. Changing the current object only changes data. The old code becomes replaceable when the last activation using it has returned. An idle bank can stay cached indefinitely.

For the example above, a valid layout could be as follows. All sizes are hypothetical final linked KiB.

| RAM slot | Capacity | Alternative payloads | May remain active under |
| --- | ---: | --- | --- |
| A | 320 | Field 300, Battle 310, Menu 80 | Resident main loop |
| B | 224 | Damage 190, Animation 210 | Battle in A |
| C | 96 | Weather 72, Status 80 | Damage or Animation in B |

A possible trace shows why nesting works.

| Event | A | B | C | Storage read |
| --- | --- | --- | --- | ---: |
| Field.Tick | Field active | empty | empty | 300 KiB |
| Field returns a battle request | Field idle | empty | empty | 0 |
| Loop invokes Battle.Tick | Battle active | empty | empty | 310 KiB |
| Battle calls Damage | Battle active | Damage active | empty | 190 KiB |
| Damage calls Weather | Battle active | Damage active | Weather active | 72 KiB |
| Weather and Damage return | Battle active | Damage idle | Weather idle | 0 |
| Battle calls Animation | Battle active | Animation active | Weather idle | 210 KiB |

Battle can use 862 KiB of distinct code over time (310 + 190 + 210 + 72 + 80). It needs at most 600 KiB of those payloads at once for these paths (310 + 210 + 80). Slot reservations still cost 640 KiB. If Damage calls Animation before returning, the B assignment becomes illegal. The 710 KiB chain alone exceeds the entire pool by 70 KiB. No replacement policy fixes that chain while retaining all those return addresses.

A synchronous Field.Tick calling Battle.Tick also retains Field. A resident helper between them does not break the chain. For same-slot transitions, return a request to a resident dispatcher, then dispatch on the next iteration. Alternatively give them distinct slots if they fit. Do not silently rewrite an arbitrary call into a deferred operation. That would change return values, exceptions and ordering.

For a growing battle, split independent phases at real calls or returns. Keep battle state in ordinary heap objects. If one method itself exceeds the largest available slot, try size optimization, controlled outlining with a fresh proof, or a source split. A method cannot straddle mutually exclusive banks. If a truly simultaneous working set is too large, reject the layout.

### Optional synchronous restoration

The [experimental restoration mode](README.md#test-synchronous-restoration) has a narrower execution contract than the default pinning model. It permits a suspended return PC to point into a temporarily absent bank only while its sole path back crosses the resident gate that owes the restoration. No other user of that address is permitted. An active native walker or saved pointer into a suspended body would violate this requirement.

At saturation every unlocked slot is active. Always suspend the same unlocked slot and save its bank and activation count in the entering frame. Deeper hits on any occupied slot return with that slot still pinned by its earlier owner. Deeper misses must therefore suspend the same slot again. By induction on nested returns, the exact prior bytes and pin count are restored before each caller resumes. The proof requires synchronous control flow, checked loads and a bounded activation stack. Preloaded banks cannot be suspended. Emulated exceptions must unwind through the same gate returns, including exceptions raised while filtering. A failed restoration stops in resident code.

## Build pipeline

Proposed settings are EmbeddedCodeMode = Static, Plan or Overlay, EmbeddedMemoryLayout for the host contract, and optional EmbeddedOverlayRules and EmbeddedOverlayProfile inputs. The package scripts implement them today as OVERLAY_MODE, OVERLAY_RULES and the console defaults. Static is the default. Plan produces a report even on overflow and never publishes an invalid ROM. Overlay enables automatic grouping with optional project rules for residency, grouping, separation and named slots. No scene interface or attributes are required. Rules may constrain placement but cannot assert away a possible call.

1. ILC records stable method identities including generic instantiations and ABI variants, all roots, exported entries, address uses and legal indirect targets. Preserve provenance through LLVM optimization. Keep optional developer hints in a sidecar keyed by assembly and full signature. Diagnose stale or ambiguous rules.
2. Compile optimized function sections. Capture actual post-optimization calls, tail calls, aliases, outlined helpers, constants, relocations and native imports. Reconcile with ILC information. Keep a single owner for shared generic bodies, identical-code folds and thunks. Disable merging across incompatible placements. Account for inlined bytes in the caller.
3. Mark boot, loader, storage, GC, exception machinery, interrupt paths and audited native entry paths that cannot load code resident, including their required dependencies. Keep writable statics, method tables, frozen objects, generic dictionaries, GC descriptors and escaping data resident in version one. Only move immutable data whose references are proven local to the bank. Include static constructors and callbacks in the graph.
4. Build a conservative graph of synchronous activations. For each caller that can remain live, mark every different reachable bank as conflicting, including paths through resident functions. Take the union across all legal indirect targets. Sibling alternatives do not conflict solely because they share a caller. Same-bank recursion reuses code. A cycle spanning multiple banks requires distinct non-overlapping slots for all banks on that cycle or co-location. Do not assume a tail call releases the caller unless the final ABI proves it. Treat it as a normal call initially.
5. Collapse strongly connected components as placement candidates. Group functions with frequent internal calls and compatible lifetimes. Avoid grouping unrelated ancestors and descendants into large banks. Construct a bank conflict graph, assign conflicting banks different slots, and minimize the sum of aligned maxima per slot plus resident overhead. Use deterministic greedy packing followed by bounded search or an exact solver for small graphs. A failed heuristic means no plan was found. Report a proven impossibility only with a lower bound or exhaustive proof.
6. Generate permanent entry stubs and link each payload at its assigned execution address with separate package offsets. Use separate bank links or a linker overlay layout. Exclude bank contents from the boot copy. Archive per-bank symbols and address maps for debugging. Recompute sizes after branch relaxation and veneers, rerun placement if necessary, and stop with a diagnostic on non-convergence.
7. Independently validate final relocations, entry addresses, slot intervals and all conflict edges. Reject raw cross-bank code/data references, unknown targets, missing roots, unsupported relocations and unresolved symbols. Validate the actual boot image and each payload against the manifest before publishing.

### Dispatch and escape rules

| Mechanism | Required handling |
| --- | --- |
| if, switch, pattern matching | Include possible synchronous calls. Local switch tables travel with their function. |
| Virtual or interface call | Use closed-world reachable implementations, including generic variants. Store stable entries in vtables and dispatch caches. |
| Delegate, function pointer, reflection | Use stable entries for address identity. Bound the target set conservatively. Reject unbounded raw pointers or make the whole affected path resident. |
| Async or iterator | Each MoveNext is a fresh entry after an actual return. A synchronous completion or inline continuation still nests. Hoisted state stays resident or on the heap. |
| Native callback | Model possible synchronous reentry through the host contract. IRQ handlers require a resident-only closure. Reject callbacks without a verifiable contract. |
| Multiple threads, fibers or suspended stacks | Reject overlay access from additional contexts in version one. A suspended caller still pins its bank. |
| Unsafe pointer into code or bank data | Reject escape or force the referenced object resident. Keep saved PCs for diagnostics as bank ID plus offset. |

When an indirect call cannot be narrowed, include all compatible address-taken targets if that set is sound. If it is not bounded, reject the affected overlay path with the call site. A profile containing only one observed class never removes another legal class.

## Custom collections and dynamic entity sets

Consider 100 reachable implementations of IEntity.Update and ten distinct types visited each frame. The same analysis applies to an array, a custom sparse set, a linked list or an ECS query. The compiler analyzes the call site after optimization. It never infers a safety bound from a container's name, count or sampled contents.

| Execution pattern | Consequence |
| --- | --- |
| A resident loop invokes each entity and gets control back | The 100 targets are alternatives. One slot can be safe when no other edge nests them. |
| The custom enumerator invokes a visitor before it returns | Its bank remains pinned during the visitor. Include comparer, equality, hashing, sort, operator, disposal and iterator callbacks wherever they can execute user code. |
| An entity calls another through a registry, event or script | The original activation stays live. If every implementation can recursively invoke every other one, all 100 banks may conflict. A sample with ten objects gives no upper bound. |
| A struct implementation is boxed, constrained or devirtualized | Analyze the actual unboxing thunk, shared generic body, direct or indirect edge. Charge compiler specializations separately. |
| Entities spawn, disappear or are reordered mid-frame | Re-evaluate the actual dispatch on every call. Object destruction never authorizes eviction. A collection version exception follows normal unwinding. |
| A custom container stores native addresses or delayed work | Retain stable entries and rooted state. Reject a raw payload address that outlives its activation. A queued call is independent only if the previous chain really ended. |

### A safe layout can still stall

Assume ten different banks are invoked in the same cyclic order every frame, with a cold start, no other accesses and no nesting. One shared slot causes ten loads per frame forever. Ten distinct slots cause ten initial loads then zero. Nine interchangeable slots with least-recently-used eviction also miss on every access. Neither hit counts nor the number of instances describes this behavior. Measure the ordered sequence, bytes read and worst contiguous stall.

For a guaranteed code-I/O-free phase, compute the union of possible callees over the entire interval, including newly selected types, cleanup and synchronous callbacks. Reserve mutually disjoint capacity for all distinct banks in that union and any live ancestors. Preload and lock the set before the interval, prevent prefetch from displacing it and release locks on every exit. Nested phases inherit outer locks. Include setup calls made while locks are held. If all 100 types are possible inside the phase, cover all 100 or reject that guarantee. A host may admit a smaller set at a checked boundary only if every subsequent dispatch is constrained to that set and new admissions are deferred. Version one uses the static union. This guarantee covers code fetches only.

## Optional interchangeable slots

Version one uses fixed addresses. The following extension requires separate validation. It allows unrelated entities to share idle capacity without tracking hot classes or moving active code.

Partition slots into disjoint pools. Within one pool all slots have equal size and alignment. Assign each bank to exactly one pool and prove it can execute in **every** slot there. Initially link one verified payload variant per legal address, counting the extra ROM cost. A later relocator needs its own checked relocation and branch-range proof. All external references use the same permanent entry regardless of variant. A bank tied to a specific address belongs in a fixed slot outside the pool.

For a pool of K slots, require a proper coloring of its conflict graph with at most K colors. The verifier checks the supplied assignment one edge at a time. Colors certify capacity, they do not prescribe runtime positions. Simultaneously live distinct banks, including phase locks, are pairwise conflicting and therefore have distinct colors. On a miss the new bank needs a different color from every live bank in its pool, so at most K minus one slots can be protected. This proves an eligible slot exists for every legal miss regardless of history. A coloring failure can be conservative. Reject this placement or try another grouping.

Maintain one loaded copy per bank. Within the requested size class, choose an empty slot first, then the least recently used unlocked slot with no live callers. Stamp a slot on entry and restoration. Unsigned age comparisons can wrap without affecting lock or pin safety. Verify the bank-to-slot reverse map on every hit and invalidate the old mapping before overwrite. If every unlocked slot has live callers, use nested restoration when enabled or report a fault. Budget the directory, gates, activation records and alignment in addition to the slot records.

## Runtime protocol

Generate a resident directory with a build ID, bank ID, slot, destination, alignment, stored and expanded lengths, ROM offset and checksum. Store entry offsets and ARM/Thumb state in immutable stub descriptors. Keep the entire directory resident in version one. Each slot records loaded ID, state, generation and active depth. Reserve bounded activation records for cross-bank calls. Include their actual linked sizes in the budget. No method frequency counters are required in production.

Use a compiler-generated ABI-aware wrapper for each externally callable bank entry. Direct calls inside a bank can bypass it. A wrapper must preserve arguments, generic context, return registers, stack alignment, hidden result pointers, interworking state and GC visibility. The wrapper and cleanup execute in resident memory. A raw branch that only swaps code on entry cannot track returns.

1. Check the execution context and activation capacity. On a hit increment the active depth. On a miss require zero depth and zero locks in the target slot and acquire a non-reentrant loader guard. A conflict is a violated build invariant, never a request to wait for the caller.
2. Mark the slot invalid before overwrite. Read through a resident host storage API. Validate bounds and checksum. Use bounded scratch and a resident failure path. For initial implementation use uncompressed payloads and CPU copies. Do not allocate managed memory, invoke arbitrary callbacks or block with interrupts disabled. Keep the loader GC-safe or restrict switching to a verified no-GC section under the single-context contract.
3. Before execution, clean affected ARM9 data cache lines, drain writes, invalidate instruction cache for the rewritten code and perform the target-required instruction synchronization using reviewed SDK routines. Align ranges to cache lines and isolate neighboring data. DMA requires a separate coherency protocol. Publish the new ID only after success, pin it and release the guard.
4. Invoke the body. Keep the slot pinned until all normal and exceptional exits from that activation, including filters and finally blocks. Pop exactly once when control leaves the wrapper. A gated nested call to the same bank increments depth. Check overflow and underflow.
5. On read failure, leave the slot invalid and stop through a resident diagnostic path in version one. Do not resume a half-loaded body. On invariant violation record caller, requested bank, active chain and build ID. Never overwrite a pinned slot. Any future prefetch must respect both pins and phase locks.

Integrate cleanup with the target's [LLVM exception implementation](../../../src/coreclr/nativeaot/Runtime.Base/src/System/Runtime/ExceptionHandling.Llvm.cs) and [LLVM code generation](../../../src/coreclr/jit/llvmcodegen.cpp). Verify the generated emulated exception paths and shadow-stack handling. A native C return hook alone is insufficient. Where cleanup or safepoint support is missing, keep the path resident or reject the build. Disable cross-bank tail-call lowering initially. Exclude longjmp and untracked stack switching across wrappers.

### Boundary cases that require explicit handling

| Boundary | Required rule and failure behavior |
| --- | --- |
| Direct recursion, mutual recursion and reentry into the same bank | Count each gated activation, reuse the loaded body and preserve all outstanding returns. Reserve activation space before entry. Check native, managed and shadow stacks including large frames, dynamic stack allocation and interrupt headroom before use. Reject unguarded paths. A direct internal call relies on its enclosing pin. |
| Interface caches, delegates, multicast invocation and event removal | The [interface dispatch cache](../../../src/coreclr/nativeaot/Runtime.Base/src/System/Runtime/CachedInterfaceDispatch.cs), generic dictionaries, delegate equality and exported pointers must use stable entries. Cache hits after eviction must pass the same gate. Removing a subscription cannot release an in-flight call. |
| Reflection, dynamic loading and scripting | Bound reflection targets by rooted metadata and actual allowed signatures. Include every script-accessible host callback. Reject runtime code generation, unverified plugins and opaque call targets that escape the closed world. |
| Static initialization and thread-local state | Include lazy initialization and recursive initialization edges. Preserve initialized, in-progress and failed states across eviction. Never rerun a type initializer on reload. Resident static data includes mutable caches and TLS. |
| GC, interior pointers, finalization and stack walking | Root gate arguments and results across every safepoint. Keep stack maps, unwind descriptors and handler lookup valid for each live variant. A managed object pin does not pin code. GC-critical paths cannot load banks. Run finalizers only at verified safe dispatch points or require a resident closure. |
| Filters, finally, fault, rethrow and cancellation | Include first-pass filters, nested exceptions thrown from filters or cleanup, and second-pass unwinding. Release pins in the actual unwind protocol. A stored exception, trace or profiler sample must retain symbolic identity rather than a reusable raw PC. Reject incomplete cleanup coverage. |
| Async, iterator disposal, coroutines and fibers | Heap state can resume through a gate. Treat eager execution, synchronous cancellation and disposal as nested calls. A stackful yield retains its entire chain. Reject stack switching with live banks in version one. |
| Native calls, interrupts, audio, timers and ARM7 | Require an audited import summary covering callbacks, retained pointers, thread, blocking and memory effects. IRQ and other execution contexts may enqueue work using resident-only paths. No bank loading from interrupt, audio deadline, collector or loader contexts. ARM7 and DMA must never write the arena or retain an overlay address. |
| Locks and reentrant I/O | Include synchronous callbacks from storage, logging, allocators and wait loops. Require a resident storage path with bounded timeout independent of game locks, event pumps and overlay code. Forbid a miss while holding a resource required by that path. Reject unknown dependencies or require preloaded code there. |
| Tail transfers, assembly, computed jumps and data escape | Verify local jump tables, veneers, literal pools, function aliases and address arithmetic. Prevent linker folding of distinct observable entries. Reject saved return addresses used after release, unmanaged jumps across gates and untracked code pointers embedded in tables. |
| Reset, suspend, saves and reload | Quiesce at a verified boundary with no live bank before discarding the table. On wake preserve both code and matching pins or cold restart. Never serialize process pointers in game saves. Reject mismatched package generations, stale manifests and partial updates. |
| Trace loss and diagnostic recursion | Record a bounded fault ID, build ID, bank, slot and caller before any optional printing. Use resident code and reserved storage only. If logging itself fails, stop without re-entering the loader. |

### Slot transitions and failure atomicity

A slot starts empty. A ready slot may have zero or more gate pins and phase locks. Only an empty or unprotected ready slot can enter loading. Loading is invisible to dispatch. Validate the variant, synchronize executable memory and commit its identity and initial pin or lock together before making the slot ready. A failed transfer leaves it invalid. No second request can observe a partially initialized slot. Version one permits only synchronous loading on the owning context and disables speculative prefetch.

Use checked arithmetic for offsets, alignment, length sums, identifiers, counters and generation changes. Validate the full source and destination intervals before the first copy. Reject duplicate IDs, wrong-slot variants, out-of-range entry offsets, invalid ARM/Thumb state, overlapping payload destinations, truncated reads, unexpected compression and directory cycles. Clear unused executable tails or trap-fill them, and synchronize the entire rewritten extent. Never use a wrapped generation to validate an old token. A generation reset requires a quiescent restart.

## Observability and growth

Emit a human-readable report and a machine-readable layout with stable IDs. Include per-region high water and slack, boot and payload bytes, resident costs by owner, largest methods, bank membership, slot maxima, conflict witnesses, uncertain call sites, wrapper and metadata costs, and deltas from a prior build. Distinguish the sum of unique stored code, the reserved slot footprint and the largest proven simultaneous lower bound.

A development-only trace records frame, timestamp, call site, resolved destination, entry or exit, bank, slot, hit or miss, bytes read, loader ticks and active depth. Use a bounded ring with a dropped-event counter. Replay ordered events on the host to compare layouts, including alternating siblings. Reject incomplete traces for exact replay. Symbolize using the matching build ID. Measure storage latency, misses per frame, p95/p99 and worst frame, maximum pinned bytes, heap and stack peaks. Separate cold loading from steady play. Aggregate coverage alone cannot predict reload churn.

Use profiles only for ordering, grouping, residency and optional prefetch. A legal but frequently alternating pair may need separate slots even if sharing is safe. Allow a host-defined no-I/O phase with a verified preloaded closure and a build error if it does not fit. For ordinary gameplay use measured performance thresholds in CI. A static fit guarantee does not bound storage latency.

### Publish failures

The [package tests](README.md#run-the-custom-collection-test) exercise these checks.
They cover the single-threaded package host. The checks cannot prove arbitrary stack
use, native callback behavior or storage progress.

| Code | Package check | Action |
| --- | --- | --- |
| OVL100 | Static boot span 3,145,728 B exceeds 2,867,200 B by 278,528 B | Inspect breakdown, trim or enable overlay planning |
| OVL110 | Fixed allocations exceed physical RAM even with zero bank space | Reduce resident metadata, data or host reservations |
| OVL120 | Two possibly live banks compete for the only unlocked slot | Add a slot or enable synchronous restoration where supported |
| OVL121 | Locked banks and working space or a direct call chain exceed slot capacity | Reduce preloads, regroup methods or add slots |
| OVL122 | Greedy placement failed without a more specific diagnosis | Inspect conflicts in plan.json. This does not prove that every assignment fails. |
| OVL130 | Unknown callback target at a named import or escaping bank address | Supply a verifiable contract or keep affected code resident |
| OVL140 | Final veneers or payload alignment exceed slot capacity | Replan from final sizes and report largest contributors |
| OVL150 | Concurrent or thread-stress host requested with overlays | Use the single-threaded host or Static |
| OVL160 | No-I/O phase can reach a bank outside the reserved set | Expand the preloaded set or move dispatch beyond the phase |
| OVL170 | Capacity certificate is incomplete, inconsistent or stale | Regenerate the plan and relink |
| OVL180 | Missing or empty host stack or memory window, or invalid ARM7 range | Check the host symbols and ARM7 image |
| OVL190 | Invalid console link setting, such as a DS fallback ROM name with a directory | Use a plain root filename |

Recompute the proof on every publish. A new scene that fits an existing mutually exclusive slot may increase only ROM, directory, stubs and type data. A new virtual implementation, callback or static initializer can introduce a new conflict even when code size barely changes. A new effect can increase the largest bank. Check all three cases automatically.

## Implementation and acceptance

1. **Budget checker.** Integrate with the DS packaging link, starting with [package smoke](../package-smoke/Smoke.targets). Compare map, ELF and package against the host layout. Test exact fit, one-byte overflow, holes, BSS, alignment, shared ARM7 regions, aliases and boot copy. Fail on unresolved links.
2. **Planner and verifier.** Test sibling reuse, nested banks, recursion, indirect class switches, default interface implementations, generic sharing, native reentry and unknown pointers. Compare small generated graphs against exhaustive assignments. Every accepted plan must pass an independent conflict and relocation audit. Ensure adding an unseen implementation triggers revalidation.
3. **Runtime prototype.** Run the same managed scene tests with static and overlay builds. Alternate two different functions at the same address for 10,000 swaps, check deterministic output and zero residual pins. Test a three-level chain, same-bank recursion, exceptions through multiple wrappers, filters, finally, GC stress, delegates surviving replacement, synchronous and deferred continuations. Inject short reads, corrupt payloads and a pinned-slot request. Require controlled failures and no execution of stale bytes.
4. **Hardware validation.** Verify on original DS hardware as well as an interpreter. Exercise real storage, instruction cache replacement, interrupts and audio. Compare cold and warm timings against the same static test when it fits. Require zero storage misses in declared no-I/O intervals and zero dropped events in acceptance traces.
5. **Application validation.** Exercise several unrelated games or synthetic hosts, including class-driven scenes and large nested subsystems. For OpenMon replay field, battle entry, turn resolution, animation, menu, save/load and return. Check state hashes and enforced host memory ceilings. Test a deliberate oversize expansion with a useful failing diagnostic. Do not claim full-game feasibility until a complete native link and these measurements exist.

### Adversarial acceptance matrix

Run each applicable fixture with optimization, function merging and trimming enabled and disabled. For successful executions compare state and observable callback order with an unbanked reference. Record the peak protected set and check every gate against the manifest. For failures verify the named diagnostic and that no protected bytes changed.

| Fixture | Pass condition |
| --- | --- |
| Custom collection with 100 implementations, ten cyclic targets and a type missing from the profile | First-use dispatch is correct. The isolated one-slot, nine-slot LRU reference and ten-slot traces match the predicted counts. Verify eviction with pinned slots separately. |
| Add one recursive interface edge through a resident visitor | Recompute conflicts. Reject a forced shared slot with a witness. Verify same-bank recursion does not consume another slot. |
| All slot histories for small pools, including idle permutations, phase locks and repeated calls | Exhaustively check no legal miss lacks a victim. An invalid color certificate, missing variant or forced conflicting lock fails verification. |
| Outer filter invokes a third bank before inner unwind, finally throws, native callback reenters | Preserve all still-live callers, release each pin exactly once or reject the unsupported path before publishing. |
| Dispatch cache hit after eviction, boxed generic, failed type initializer, GC during a gate, async inline and delayed completion | Preserve identity, exception state, object roots and the correct nesting on each path. |
| IRQ during each loading step, storage timeout, wrong build ID, bad lengths, counter overflow and reset | No partially loaded instructions execute. No fault recurses into storage. Unsupported contexts cannot publish. |
| No-I/O phase with an unobserved callback and nested locks | Preload the full verified closure or reject. Count zero code reads within a successfully admitted phase. |
| Inject an unclassified branch, unknown native callback, escaped pointer and missing unwind cleanup | Each mutation independently prevents publishing, including in a previously green incremental build. |

## OpenMon sizing evidence

The experimental full ARM9 map estimated 13,006,840 load bytes, including 10,457,062 bytes of managed text. Subtraction leaves 2,549,778 bytes plus 107,212 bytes of main BSS before a full engine, reserved heap, banks and new dispatch costs. This is a failed-link estimate. Relinking changes padding and veneers. Treat resident data reduction as a separate workstream.

The smaller Pallet Town build ran for 1,800 frames. Its walking union covered 34 managed functions totaling 14,764 baseline bytes across five aligned 32 KiB regions. This supports investigating placement. It provides no battle trace, storage timing or proof of a 640 KiB pool. The example capacities above are independent of these measurements.
