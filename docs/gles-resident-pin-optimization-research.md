# Resident upload Pin/Unpin: BSD and RT-Thread research

## Scope and measured baseline

Research against Podish `05005870`. This is not an implementation or a new
performance result. The existing one-copy shared ANGLE Worker upload still
requires independently retained resident pages until positive consumer
settlement. Guest SMP is excluded from this route.

The [synchronous pump qualification](gles-shared-worker-synchronous-pump.md)
measured the following on the real shared CoreCLR Wasm runtime (sync pump,
three independent runs per phase, median milliseconds):

| Texture / phase | Pages (approx.) | Pin (all qualification) | Unpin | Host reply | Guest ioctl |
| --- | ---: | ---: | ---: | ---: | ---: |
| 2160 × 2400 subimage | 5,063 | 2.165 | 0.300 | 2.415 | 7 |
| 2160 × 2400 image | 5,063 | 1.780 | 0.190 | 2.475 | 5 |
| 4096² subimage | 16,384 | 8.780 | 0.805 | 7.570 | 21 |
| 4096² image | 16,384 | 4.295 | 0.355 | 1.795 | 10 |

The 4K fixture includes a concurrent Guest pthread. Operation, warmth and
scheduling differ between the two phases. Host reply is not GPU completion;
the pin measurement is not isolated reference-counting time.

## What the upstream kernels actually do

Source inspection (upstream repositories accessed 2026-12-09):

- **FreeBSD:** [vm_fault.c](https://github.com/freebsd/freebsd-src/blob/main/sys/vm/vm_fault.c),
  `vm_fault_hold_pages` / `vm_fault_quick_hold_pages`, takes virtual range,
  protection, a page-reference output array and capacity. First tries the
  existing mappings for each page, then (where permitted) faults in missing
  pages. Failure unwires previously held pages; success returns the set of
  retained physical page objects, not just addresses.
  [AArch64 pmap.c](https://github.com/freebsd/freebsd-src/blob/main/sys/arm64/arm64/pmap.c),
  `pmap_extract_and_hold`, synchronizes the mapping lookup with acquiring its
  page reference. [vm_page.c](https://github.com/freebsd/freebsd-src/blob/main/sys/vm/vm_page.c),
  `vm_page_wire_mapped`, uses atomic reference-state updates and may fail
  when a mapping is being destroyed. `vm_page_unwire` handles the final
  release and page-queue/freeing consequences. This is the closest model
  to a Podish physical-backing lease. It still iterates pages; its range API
  does not mean one pin for an arbitrary virtual range.
- **NetBSD:** [uvm_glue.c](https://github.com/NetBSD/src/blob/trunk/sys/uvm/uvm_glue.c),
  `uvm_vslock` / `uvm_vsunlock` takes a virtual range for I/O.
  [uvm_fault.c](https://github.com/NetBSD/src/blob/trunk/sys/uvm/uvm_fault.c),
  `uvm_fault_wire`, wires page by page and unwires the successful prefix
  on failure. Range unwire works through the mapping under a map read
  lock. This is useful transaction shape, but not a direct implementation of
  our independently retained backing after Guest unmap or exit.
- **OpenBSD:** [uvm_glue.c](https://github.com/openbsd/src/blob/master/sys/uvm/uvm_glue.c),
  normal `uvm_vslock` uses `uvm_map_pageable`; its separate
  `uvm_vslock_device` path handles device reachability and map stability.
  [uvm_fault.c](https://github.com/openbsd/src/blob/master/sys/uvm/uvm_fault.c)
  also wires a page at a time with prefix rollback. Device-specific
  mapping/locking must not be equated to our worker's backing lease.
- **RT-Thread Smart:** [mm_page.c](https://github.com/RT-Thread/rt-thread/blob/master/components/mm/mm_page.c),
  `rt_page_ref_inc` / `rt_page_ref_get` use a page-manager lock and
  `size_bits` to locate a buddy allocation's group head, where the reference
  count lives. `rt_pages_free` decrements the allocation reference and
  merges eligible buddy blocks only at final release. This is **one ref per
  genuine allocation unit**, not an arbitrary aggregation of neighboring
  independently allocated pages. [lwp_user_mm.c](https://github.com/RT-Thread/rt-thread/blob/master/components/lwp/lwp_user_mm.c)
  separately performs LWP user-range and page-access handling; the allocator
  reference functions are not themselves user-pointer validation or an
  asynchronous DMA API.

## Current Podish cost decomposition

`Podish.Core/Graphics/GuestMemory.cs`, `TryBorrowResidentInput`:

1. Range/VMA qualification (bounded, private anonymous, readable,
   non-executable, not file-backed).
2. For each page, `Engine.GetPhysicalAddressSafe` in
   `Fiberish.Core/Core/Engine.cs` first invokes
   `EnsureAddressSpaceSynchronized`, then crosses the managed/native boundary
   into the architecture's safe nonfaulting read resolver. Synchronization
   checks pending native remaps, write-protection coherence and code-cache
   invalidation. It is currently repeated despite a single scheduler-owned
   non-SMP qualification loop.
3. Each page also performs a managed binding lookup and checks resident
   backing, original AnonVma/index, anonymous/pool kind, exactly one mapping
   and resident owner, and both managed/native pointer identity. Several
   `HostPageRef` properties separately resolve the same generation-tagged slot.
4. `ResidentInput.Add` checks pool-segment identity for adjacent pointers,
   pins the page under `HostPageTableState.Gate` and records it in a growing
   list. Segment descriptors coalesce by real pool allocation identity.
5. Release walks retained `HostPageRef` instances, not the Guest VA.
   `Unpin` takes the gate per page and checks whether removal may be needed.
   Actual removal rechecks generation and every owning reference under the
   gate, and releases the backing after leaving it.

For a page-aligned 64 MiB request this means 16,384 address-space synchronization
calls, 16,384 native safe translations, 16,384 managed binding lookups and at
least 32,768 gate acquisitions for ordinary acquire/release, excluding any
final removal work. Only 17 descriptors were emitted by the measured 4K
fixture. These are **source-derived operation counts**, not per-stage timing.

Relevant existing primitives:
- `Engine.CollectMappedPages` / `AArch64_CollectMappedPages` in
  `libfibercpu/src/bindings.cpp` already collect bounded native mapping ranges.
  This enumeration is **not** a pin API: it visits present mappings, may
  skip holes and reports permissions. Any reuse must prove exact coverage
  and safe-read equivalence for each architecture.
- `AdaptivePageBindingIndex` already uses dense blocks of 64 pages when
  locality justifies them; sequential read lookups have a cached block.
  A new general-purpose mapping index is not the first priority.
- `BackingPagePool` uses 4 MiB segments, but individual 4 KiB slots can
  be allocated/released independently. `BackingPageHandle.SharesPooledSegment`
  authenticates common allocation identity; it does not establish exclusive
  ownership of the entire segment.
- `ProcessAddressSpaceSync.AddressSpaceScope` is a no-op for the single-thread
  scheduler. The current resident qualification depends on scheduler-owner
  execution with no suspension or Guest address-space mutation during the
  check, and explicitly falls back for SMP. It is not a general VM lock.

## Proposed experiment order

A. **Batch checked native translation** (first, FreeBSD-like). Keep the
   existing synchronization and safe per-page translation semantics, but
   qualify a bounded block of pages within one native call after address-space
   synchronization. Prefer a small fixed scratch buffer, e.g. 64/256 pages,
   rather than an unbounded stack allocation. Keep both native and managed
   identity checks; missing, unreadable or mismatched entries cause the same
   checked fallback. No page faults, await or Guest scheduling during capture.
   Positive consumer submission remains a separate step. Measure this change
   independently; use existing collection APIs only if equivalent.

B. **Batch managed pin bookkeeping**. Under the same table owner/gate,
   validate the live slot and its identity once, check the existing resident,
   mapping, kind, pointer and pool requirements, then take the page reference.
   Do so for a bounded batch; validate all constituent pages. Reserve
   bookkeeping storage before taking a pin or provide exact rollback.
   Batch release ordinary retained pages, with the existing rechecked
   final-removal path for detached pages and backing release outside the gate.
   Do not turn the current per-page refs into unverified atomic increments.
   Do not release by virtual address (it may now map other backing).
   Try this only after separate measurement of A.

C. **Allocation/group reference** (RT-Thread-inspired, later). A genuine
   allocation-unit lease could be revisited if the pool explicitly represents
   an independently retained run and accounts for its lifetime. Today merely
   pinning a 4 MiB segment is insufficient: preventing segment destruction
   alone does not prevent an individual page slot from being reused. Pinning
   unrelated slots or holding a whole VMA to avoid validating its pages would
   not preserve the existing ownership and isolation contract. Do not implement
   this as a shortcut.

For 64-page batching, the 4K case would have 256 native calls (and potentially
256 lock acquisitions each for acquire/release) instead of 16,384 each.
For page-aligned 2160x2400 this would be 80 batches. These are theoretical
call-count reductions, **not an estimated speedup**.

## Qualification before accepting an optimization

- Compare same shared CoreCLR Wasm runtime, exact Guest fixture and same sync
  pump. Separate original, A-only, B-only if practical, and combined variants.
  Interleave warm and cold samples; report count, median and distribution.
- Measure synchronization/translation, managed binding+validation, reference
  acquisition/segment bookkeeping, release and end-to-end Guest elapsed.
  Use whole batch/phase timing or isolated bounded diagnostic passes; avoid
  high-overhead clocks for every page and avoid treating warmed diagnostic
  passes as the original production time. Count metadata allocations and calls
  separately. Keep the original single-payload-copy path and worker reply timing.
- Use existing `GuestResidentInputTests` plus parity cases for unaligned
  ends, partial/multi-batch lengths, segment boundary and sparse/dense layouts,
  cold/unreadable/rebound pages, unsupported owner types, fork, protection
  changes, partial acquisition failure, last-ref teardown and clean release.
- Verify Prepared/Submitted/Released, runtime reservation and positive
  acknowledgment invariant, process unmap/exit/stop while held, no new
  consumer reads after release, failure/rollback, and existing checked fallback.
- Preserve max-transfer cap, architecture/user-range checks, no Guest ABI
  change, and existing SMP fallback. Run existing real Guest wire with
  both large texture sizes, exact pixels, padded/other fallback and
  concurrent-Task progress; regress the default route separately.

No production code, ABI or ANGLE patch is changed by this research.
