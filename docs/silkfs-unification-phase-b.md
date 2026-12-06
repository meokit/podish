# SilkFS unification — Phase B

Native and Browser Linux data volumes now share SilkFS schema v4, inode
semantics, archive/inbox code, logical quota and the software page cache.
The separate portable checkpoint filesystem and its legacy launch format
are removed. Existing flat-file Browser volumes are rejected rather than
silently replaced or migrated. Android storage policy and /data integration
remain Phase C work; no Android compatibility claim is made here.

## Native and Browser writeback

Dirty software-backed cache pages are gathered in ascending contiguous runs
into a pooled buffer of at most 512 KiB. Gaps, clean pages, mapped host
windows and logical EOF delimit each run. Host-mapped pages retain the
existing mapped-window flushing path. A writeback pass persists metadata once
and performs a single final durable flush when requested. The ordinary
single-page path remains available for page reclaim and individual msync.
Quota and page identity continue to be maintained by the Phase A adapter.

## OPFS architecture

The Browser project builds SQLite 3.50.4 from the official amalgamation,
verified against a pinned SHA-256 in CMake. The archive is statically linked
by the .NET 12 Emscripten toolchain. A version-1 SQLite VFS named
podish-opfs routes calls through the emulator worker's preopened metadata
handles; exclusive locking is selected **before** the first schema access,
allowing WAL without shared-memory callbacks. Schema v4, FULL synchronous
commits, foreign keys, prepared statements and inline BLOBs are exactly the
same managed implementation as Native.

Each volume is a directory:

```text
podish-data-volumes-v1/<volume-id>/
    lease.lock
    metadata.sqlite3
    metadata.sqlite3-wal
    metadata.sqlite3-shm
    metadata.sqlite3-journal
    live/<ino>.bin
```

SQLite's synchronous delete of a preopened sidecar is implemented by
truncate + flush and logical absence in xAccess; explicitly opening with
CREATE marks it present again. The empty sidecar may remain physically
present, but it is not interpreted as a live journal across restart.
A directory lock is held by the emulator worker for the session lifetime.

OPFS directory creation/open/delete and sync-handle acquisition are
asynchronous browser APIs. The emulator's synchronous managed VFS cannot
wait on promises in its own worker. A dedicated child I/O worker therefore
owns the external-payload LRU (48 SyncAccessHandles) and uses a bounded 512
KiB SharedArrayBuffer mailbox for synchronous requests from the emulator.
Metadata SQLite I/O remains directly in the emulator worker. Cache eviction
flushes and closes physical handles; logical descriptor disposal invalidates
only the descriptor, and volume close drains the pool and closes all
metadata and lease handles. A killed emulator worker releases its lease;
a fresh worker can reopen the same volume. This requires a cross-origin
isolated Browser context (already required for the runtime's SAB transport).

Browser always selects 4096-byte inline threshold and Software mode.
There is no separate Browser metadata schema or flat-file fallback.

## Data volume APIs

Native --data-volume-format silkfs is the only accepted format; quota is
optional. No prototype-specific one-vCPU restriction remains. The
--data-volume directory must be outside the session tree. Stopped
volume exports use the same streaming TAR/PAX writer on both platforms
(with optional gzip). Browser archive and upload staging files reside in
separate temporary OPFS directories. Inbox upload creates an anonymous
nlink=0 staging inode, writes in bounded batches, syncs the data, and links
it into the inbox only after successful transfer. Interrupted anonymous
staging inodes are handled by ordinary orphan cleanup. Overwrite and
symlink-inbox traversal remain disallowed.

Browser UI and worker invocation names remain compatible with the
existing Linux volume launch contract; the UI identifies the volume as
SilkFS and accurately displays unlimited quota. Android profile behavior
is unchanged. The separate statfs capacity contract is not changed.

## Final validation (2026-12-07)

Apple M5 Max, macOS 27.2.1 (26B131), SDK 12.0.100-alpha.1.26604.107.
All guest images were copied into isolated worktree artifacts. The original
shared images and the statfs implementation were not changed. Commands
used the default Release build and the published Chromium WASM bundle.

```text
dotnet test Fiberish.SilkFS.Tests/Fiberish.SilkFS.Tests.csproj -c Release
Passed!  - Failed:     0, Passed:    14, Skipped:     0, Total:    14, Duration: 69 ms

dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release
Passed!  - Failed:     0, Passed:  2568, Skipped:     1, Total:  2569, Duration: 3 s
```

The skip is the existing missing test_futex guest asset. Twelve old
format-specific checkpoint/profile tests were removed; equivalent
persistence, quotas, links, recovery and mapping coverage already exists
in the Phase A SilkFS tests. Five new tests cover unlinked inbox staging,
duplicate/invalid/quota/symlink rejection, failed-transfer cleanup,
large streaming import, namespace-only sync and bounded coalesced writes.

| Final gate | Result |
|---|---|
| Native CLI Release build | Pass |
| Native SilkFS matrix | 4 configurations, pass |
| Native Alpine matrix | 12/12 phases |
| Native quota | 3/3 phases |
| Native Alpine POSIX | 2/2 write/read phases |
| Native storage stress (both tiers, process-kill recovery, quota) | 22/22 |
| Native libfuse script (default phases) | 12/12 |
| Browser Release publish | Pass |
| Frontend ESLint (including new OPFS modules) | Pass |
| Chromium OPFS handle smoke | Exclusive lease, kill/reopen, sparse I/O, metadata durability and >48-handle LRU eviction pass |
| Browser Alpine | 2/2 write/read phases; upload and duplicate rejection, plain TAR and gzip TAR export pass |
| Browser quota | 3/3 independent workers |
| Browser libfuse script (default phases) | 12/12 |
| Browser storage stress | 17/17, including abrupt worker termination/recovery, three quota phases and 12 cold/warm cache cases |

The stopped Browser metadata SQLite file was copied out of OPFS and
opened by host SQLite. It reported schema version 4, integrity_check ok,
no foreign_key_check violations, and the expected inline BLOB rows
(25-byte regular file and 22-byte uploaded file), neither duplicated by
an external file.

## Measurements

Same bounded synthetic workload as Phase A: 1024 files of 512 bytes
with per-file sync, then 32 MiB sequential writes with a final sync.
All configurations are the corresponding implementation with unlimited
quota; one trial per row, not a statistically sampled storage benchmark.

| Inline bytes | Cache | Phase A small files/s | Phase B small files/s | Phase A bulk MiB/s | Phase B bulk MiB/s | Bulk speedup | Phase B live files |
|---:|---|---:|---:|---:|---:|---:|---:|
| 0 | HostMapped | 124.51 | 202.50 | 323.56 | 408.71 | 1.26x | 1025 |
| 4096 | HostMapped | 4852.04 | 4940.60 | 314.87 | 345.82 | 1.10x | 1 |
| 4096 | Software | 5453.70 | 5481.22 | 72.33 | 1012.40 | 14.00x | 1 |
| 0 | Software | 237.49 | 195.40 | 78.76 | 1839.29 | 23.35x | 1025 |

The software-mode improvement is also visible in real Native Alpine
3.22.0 ARM64 (512 files of 512 bytes, synced 32 MiB bulk write; end-to-end
wall rates include startup/sync/teardown):

| Inline bytes | Cache | Phase A small files/s | Phase B small files/s | Phase A bulk MiB/s | Phase B bulk MiB/s | Bulk speedup | Phase B live files |
|---:|---|---:|---:|---:|---:|---:|---:|
| 0 | HostMapped | 180.59 | 169.88 | 93.85 | 88.42 | 0.94x | 513 |
| 4096 | HostMapped | 1299.67 | 1271.10 | 86.29 | 83.62 | 0.97x | 1 |
| 4096 | Software | 1311.35 | 1269.99 | 22.07 | 107.39 | 4.87x | 1 |
| 0 | Software | 210.58 | 203.32 | 36.16 | 102.12 | 2.82x | 513 |

The Native default remains 4096 + Auto; Software is now substantially
faster for durable bulk writeback in the measured workloads. Inlining
still eliminates all external small-file payloads in both matrices.

Browser storage-only portion of the final Chromium stress run (instrumented
SQLite and payload I/O, 2048 sequential 4 KiB blocks, 256 4 KiB files and
1024 random updates):

- Sequential 8 MiB write: 107.785 ms, final fsync 15.040 ms; **65.13 MiB/s**
  guest write + fsync rate.
- Random 4 MiB overwrite: 49.650 ms + 6.460 ms fsync.
- 256 small-file creates: 1250.435 ms + 1.070 ms directory fsync,
  approximately **204.55 files/s**.
- Shared mmap dirtying and msync: 2.820 ms + 54.815 ms.
- Durable crash marker to worker termination, then independent recovery:
  both passed; host wall times 2351 ms and 1512 ms respectively.
- Exactly **one external live payload** remained in the stress volume
  after recovery; its small files are inline. Total OPFS volume logical
  file lengths after recovery: 9,637,888 bytes.

These are guest workload timings or end-to-end host timings as indicated,
not a physical flash-device throughput guarantee. Profiling includes
instrumentation overhead. Browser Phase A did not run SilkFS on OPFS, so
there is no comparable Browser Phase A SilkFS rate.

Raw numerical results are committed in
[silkfs-unification-phase-b-results.json](silkfs-unification-phase-b-results.json).
Full logs, copied fixtures and published bundles remain in the ignored
worktree directory artifacts/silkfs-phase-b/.

## Reproduction

Use the pinned SDK and fresh output directories, and copy fixture images
before running any guest. Build the CLI, then use the existing tests/storage
Native and Browser runners with SilkFS as the only format. The documented
Phase A synthetic and Alpine matrix commands still work. For Browser,
publish Podish.Browser in Release, run frontend npm run lint, then run
opfs_handle_smoke.py, browser-alpine.py (with POSIX, upload and export
options and separately quota-only), fuse/browser-libfuse.py and
browser-storage-stress.py against the published wwwroot. No external web
service, legacy backend, or Android guest is required.

### Post-commit repeat

The implementation commit 568b544e was formatted by the repository's
C formatting hook. The same Release unit tests, Native CLI/benchmark,
Native quota/POSIX/stress/FUSE, Browser publish/ESLint, and all Browser
smoke/POSIX/upload/export/quota/FUSE/stress gates were rerun against
that exact committed source tree. Counts were identical: 14/14 repository
tests, 2568 pass and one existing skip in the full suite, 22/22 Native
stress, 12/12 each Native and Browser FUSE, and 17/17 Browser stress/cache
cases. A removed-format CLI invocation was explicitly rejected with exit
125 and no volume directory created.

The repeated synthetic measurement was 423.06, 316.87, 730.14 and
1523.65 MiB/s in the four table rows respectively. This is 10.09x and
19.34x the original Phase A Software rates, demonstrating the expected
trial-to-trial variation without changing the conclusion. Both trials
and the repeated Browser measurements are retained in the JSON results.

Copied fixture TAR SHA-256:

- Alpine FUSE/POSIX: c66646158c8ffe189659a4b3bfbaefa7d15c0d3ceae24906a069a2b9989149e9
- Native stress: 11739f608e736c86500e6a98f3077775cc0ed19eb2d687815c1ad05d4277782d
- Browser stress: 3b5e8137a505568fe3393faee3a54e2d654bc652a65791abe968e6905a2bb4d9
