# Resident input: exact backing-run references and batched MMU qualification

> Historical qualification at `15d1b11e`. Mode selectors and build
> commands below describe that archived stage. Current Browser builds
> use [the single Shared Sync transport](gles-browser-sync-only.md).

Baseline `45fc0bc1` (research only; executable baseline `05005870`).
See [BSD/RT-Thread research](gles-resident-pin-optimization-research.md).

## Design

Only the experimental shared Worker external input route uses the group
reference; the existing synchronous Native/Browser borrowed input still
uses individual HostPageRef pins. Guest SMP still uses the checked copy
fallback. The runtime already admits at most one external read reservation.

- Qualify the same bounded private, anonymous, readable non-executable VMA.
  Collect native translations in chunks of 64 pages using the existing
  AArch64/i386 mapping enumeration. Require exact ordered coverage, native
  read permission, nonzero backing and the same managed installed binding
  pointer/AnonVma/index on **every** page. The enumeration skips holes, so
  merely receiving a nonzero number of entries would not suffice.
  No fault, await, or Guest execution occurs during capture.
- Under one host-page table gate, check each captured generation-tagged
  handle, table ownership, anonymous kind, live pooled handle, installed
  pointer identity, one mapping and one resident owner. Merge only adjacent
  pages with the same actual pool allocation identity. Reject overlapping
  physical extents. All allocations for the run reference and its deferred
  sweep scratch precede publication; descriptor failure unwinds the lease.
- Publish one aggregate backing reference comprising these exact extents.
  It has one holder by construction (the existing external-read reservation),
  not an unrestricted multi-consumer pin API. The host-page table retains
  the individual owning backing handles; its removal path refuses to detach
  any exact extent member while the group reference is published. This keeps
  the pool slots allocated, charged, and unavailable for reuse. Merely
  retaining the overall 4 MiB pool would not provide this property.
- Effective per-page PinCount and host-page reference diagnostics include the
  run reference. Independent ordinary page pins continue to use their own
  scalar counts. No per-page scalar pin count is incremented by the run.
  No pointers are exposed to the Guest, and coalesced descriptors only contain
  bytes belonging to the validated input, including unaligned ends.
- On positive Worker settlement, ordinary release removes the single
  published aggregate reference; no per-page Unpin pass. If a final
  removal was attempted while the run was retained, record that a sweep is
  needed. After retirement, revisit only the held physical extents in
  bounded batches, using the existing generation/recheck/release rules;
  release individual backing handles outside the table gate. Unmap,
  process exit and unrelated Guest scheduling therefore do not release
  the source early. Runtime disposal still refuses an active read;
  direct host-page table disposal also refuses an active run.

This is a true grouped backing-lifetime reference implemented at the
owning host-page table, not a redesign of the fault allocator into
large indivisible physical allocations. The exact member validation
remains O(number of guest pages). The temporary array of checked handle/
pointer pairs is discarded after acquisition; only the run descriptors and
bounded release scratch remain for the in-flight read. The original
64 MiB cap, ABI, worker transport, cancellation, submission and positive
acknowledgment contracts are unchanged.

## Operation counts and qualification

For a page-aligned 64 MiB upload:

| Operation | Before | Run path, ordinary completion |
| --- | ---: | ---: |
| Native mapping query | 16,384 | 256 |
| Managed page validation | 16,384 | 16,384 |
| Host table gate for reference acquisition | 16,384 | 1 |
| Individual scalar Pin increment | 16,384 | 0 |
| Individual scalar Unpin decrement | 16,384 | 0 |
| Host table gate for reference retirement | 16,384 | 1 |

These are source-derived counts, excluding conditional teardown/reclaim
work and address-space synchronization internals. Run descriptors remain
bounded by the actual pool allocation and input range. On i386 the existing
wide collection wrapper also performs its own synchronization before calling
the narrow collection method.

The new managed test exercises both guest architectures, a range crossing
64-page batch and 4 MiB allocation boundaries, unaligned ends, a cold
later batch (no published group), independent synchronous scalar pins
while the group is retained, ordinary unmap, exact retained bytes and
final backing retirement. The original external-read tests still cover
process exit, runtime guard, cancellation/prepared disposal and duplicate
completion. Focused tests: 16/16 passed after fixing an initial missing
namespace import.

## Actual Browser qualification

Fresh shared CoreCLR Wasm publish using the previous private toolchain,
with identical native runtime and scatter ANGLE module. The original
synchronous scheduler pump and uploadWaitUs=0 force the deferred IPC route.
Three repeats per size/variant are run serially, interleaved:

    candidate 2160 1, baseline 2160 1, baseline 4k 1, candidate 4k 1,
    candidate 4k 2, baseline 4k 2, baseline 2160 2, candidate 2160 2,
    candidate 2160 3, baseline 2160 3, baseline 4k 3, candidate 4k 3

Use the prior publish and wire instructions, and
`tests/gles/summarize-shared-sync-pump.py --comparison backing-run EVIDENCE`.

All 12 strict wire arms passed, with two claimed and deferred direct uploads
per arm, and exact pixels. Median (n=3 per arm, ms):

| Size / phase | Pin before → run | Unpin before → run | Host settlement before → run | Guest ioctl before → run |
| --- | ---: | ---: | ---: | ---: |
| 2160×2400 subimage | 2.305 → 1.015 | .305 → .090 | 2.585 → 2.805 | 7 → 6 |
| 2160×2400 image | 1.850 → .745 | .210 → .005 | 2.880 → 2.855 | 6 → 5 |
| 4096² concurrent subimage | 8.570 → 4.130 | .745 → .175 | 9.015 → 10.520 | 23 → 18 |
| 4096² concurrent image | 4.130 → .645 | .360 → .005 | 2.170 → 1.965 | 11 → 7 |

The 4K warm image acquisition decreased about 84%; release decreased about
99%. Cold and first-call costs remain (including temporary metadata and
runtime compilation). The median host settlement of the concurrent
subimage is slower, not an improvement to the GPU copy. The 4K wire
includes padded unpack and the exact 64 MiB bounds/negative control.
Concurrent Guest progress counters (sub/image medians) were 476/428 before
and 520/401 after, demonstrating other-Task progress but not calibrated
throughput. One 4K release sample rounded to zero on the managed clock;
do not claim zero physical processing time.

The backing group changes metadata only; the sole CPU payload copy is
still direct from shared backing to the WebGPU mapped range. It does
not reduce GPU completion latency by itself. No RSS/physical-memory claim
is made from these samples. Same native runtime and shared memory
declarations (37/37); R2R artifact differs as expected.

| Artifact | SHA256 |
| --- | --- |
| Native CoreCLR runtime (identical both arms) | edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022 |
| Candidate composite R2R | c916b9caf15d1120a26c9179f738121f991a6d45fc01f7637c0f0358d92615bf |
| ANGLE Wasm (unchanged) | e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6 |
| ANGLE JS (unchanged) | ca0c8791d6ef0b795bb67d0988a003a482560287cbcc46d5e6ee27fd0ac03694 |

Evidence: `podish-backing-run.46FH07/` (fresh artifacts,
initial compile failure, focused tests, import audit and interleaved logs).
Older qualification evidence was used read-only.

Additional qualification on the fresh candidate:
- Real shared Worker forced stop while submitted, expected Guest forced
  exit after real terminal settlement: PASS.
- Real independent EGL sessions/map/fence/close, GLES3 UBO/sync/high
  pointers, ES2/ES3 external-upload validation and unchanged/updated pixels:
  PASS. Default non-shared GLES3 wire also passes.
- Real ASTC LDR: all 28 format checks plus layered, mutable, large,
  independent-reference and PBO checks PASS.
- All six .NET test projects: 6,115 passed, one existing skip, zero failed.
  Node frontend 27/27; Python bridge 16/16 and wire 20/20; generated
  ANGLE manifest scalar/float/staged pointer test PASS.

No full Android P03/P02 or game qualification was rerun; no gate is claimed
for them. The shared transport remains experimental. The earlier historical
non-PASS records remain unchanged.
