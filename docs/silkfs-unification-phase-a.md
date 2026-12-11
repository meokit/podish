# SilkFS unification — Phase A (Native)

> Historical baseline: Phase B removed the separate portable volume format.
> Current Native and Browser data volumes use [unified SilkFS](silkfs-unification-phase-b.md).

Phase A retains the Native SilkFS filesystem and its existing namespace
semantics, while separating its payload storage from the host filesystem.
Browser migration, removal of `persistentfs`, and the guest `statfs`
capacity contract are deliberately outside this change.

## Storage and cache contract

- `ISilkPayloadStore` provides inode-addressed open, existence and deletion.
  `ISilkOpenHandle` provides positional read/write, length, resize, durable flush
  and disposal. Native implements these using `live/<ino>.bin` and
  `RandomAccess`. An optional host-mapping path permits Native mapped windows;
  a software-only payload implementation does not need a host path.
- SQLite schema v4 adds `inode_inline(ino INTEGER PRIMARY KEY, data BLOB NOT
  NULL)` with a cascading foreign key to the inode. An existing v3 database
  is migrated transactionally without moving its external files; unsupported
  schema versions are still rejected. SQLite sessions use WAL with
  `synchronous=FULL`.
- New regular files begin with an empty inline row if the threshold is
  enabled. A sparse write or truncate within the threshold retains an inline
  BLOB, including zero-filled gaps. Growing beyond it first creates and
  flushes the external payload, then atomically deletes the inline row and
  updates the persisted size. A row that remains after an interrupted
  promotion is authoritative; loading the inode removes the incomplete
  external payload. The new external handle is acquired lazily for open
  descriptions created while inline.
- Promotion is one-way. An already-external inode stays external when
  truncated below the threshold. Existing inline files remain readable if
  the threshold is lowered or disabled on reopen. This avoids automatic
  conversion of existing repositories or replacing backing storage under
  live mappings.
- Inline files always use the software page cache. External files use
  `MappedFilePageCache` when supported and selected. Existing allocated
  cache pages remain authoritative for their indices during promotion; new
  misses can use host-mapped windows without invalidating live shared
  mappings. Both modes use the existing MappingBackedInode writeback and COW
  infrastructure.
- Logical quota accounts for regular-file lengths, including holes, and
  counts hardlinks once. The initial sum is calculated after orphan cleanup;
  thereafter size changes and final deletion adjust a running counter.
  A positive quota limits growth. A write that partly fits is shortened,
  subsequent growth fails with ENOSPC, shrink and overwrite remain possible,
  and open-unlinked files release their charge at final deletion. The quota
  is a mount-time limit, not a persisted setting or host disk preallocation.
  Quota-enforced vector writes use the same bounded host-buffer path as
  ordinary writes.
- Durable flushes use the payload interface and the SQLite commit rather
  than exposing a Native safe handle to the adapter. Phase A does not
  provide an asynchronous OPFS backend or certify power-loss behavior of the
  host filesystem. The supported crash-recovery invariant is inline versus
  external metadata publication and cleanup of persisted orphan records.

## Configuration

| Option | Default | Meaning |
|---|---:|---|
| `SilkFsOptions.InlineThresholdBytes` | 4096 | Inclusive inline size limit; 0 disables inlining for new files |
| `SilkFsOptions.PageCacheMode` | Auto | HostMapped when supported, otherwise Software; Software explicitly disables native mapping |
| `SilkFsOptions.QuotaBytes` | 0 | Unlimited; positive values cap logical size |
| `SilkFsOptions.PayloadStore` | Native | Inject an alternate payload store |

Native environment overrides: `SILKFS_INLINE_THRESHOLD_BYTES` and
`SILKFS_PAGE_CACHE_MODE` (Auto, HostMapped, Software). An ordinary SilkFS
mount can also specify `inline_threshold_bytes=0` for a legacy external-only
test. Data-volume quota is supplied explicitly:

```sh
podish run --rm --fs-backend layerfs \
  --data-volume /absolute/device-volume:/data \
  --data-volume-format silkfs --data-quota-bytes 67108864 \
  --tmpfs /tmp --tmpfs /run IMAGE /bin/sh
```

Omit `--data-quota-bytes` for unlimited storage. The existing
`--data-volume-format persistentfs` contract is unchanged.

## Verification (2026-12-07)

Apple M5 Max, macOS 27.2.1 (26B131), .NET SDK
`12.0.100-alpha.1.26604.107`. The prepared Alpine ARM64 3.22.0 fixture
`localhost_alpine-fuse-client-v7_3.22.0` was copied to the isolated worktree.
Its image TAR SHA-256 was
`c66646158c8ffe189659a4b3bfbaefa7d15c0d3ceae24906a069a2b9989149e9`.
No shared fixture or other worktree was modified.

```text
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release
Passed!  - Failed:     0, Passed:  2575, Skipped:     1, Total:  2576, Duration: 3 s - Fiberish.Tests.dll (net12.0)

dotnet test Fiberish.SilkFS.Tests/Fiberish.SilkFS.Tests.csproj -c Release
Passed!  - Failed:     0, Passed:    14, Skipped:     0, Total:    14, Duration: 69 ms - Fiberish.SilkFS.Tests.dll (net12.0)
```

The skipped test is the existing
`NativeContainer_ImageBacked_StartStopStart_DoesNotLoseExecutable` (its
test_futex guest asset is not part of the test flow). An initial parallel
regression run had a transient failure in the unrelated tmpfs ELF64
interpreter-exit test; that test passed alone, and the final full regression
runs passed.

New tests exercise inline sparse I/O, overwrite, hole punching, truncate,
promotion with a live shared mapping, v3 migration, interrupted promotion,
open-unlinked cleanup, hardlinks, logical quota/fragments of vector writes,
shared and private mmap writeback/COW, mremap, and remount persistence.
The existing external-backing-specific tests explicitly select external
storage, while general SilkFS tests exercise the default inline policy.

Native CLI built successfully. For each of the four storage configurations,
the existing `tests/storage/native-alpine.py --posix-probe --format silkfs`
passed separate write/read processes, namespace and metadata persistence,
shared mmap + msync, sparse positional I/O, fsync, locks, isolation and
open-unlinked semantics. `tests/storage/native-quota.py --format silkfs`
passed all three real guest phases: 4096-byte fill with ENOSPC, restart with
8192-byte quota and growth, restart with 2048-byte quota and denial of growth
until removal released space.

## Native comparative measurements

These are one bounded trial per configuration, not statistically sampled
device throughput or a comparison against an unmodified V3 executable.
All rows use the Phase A implementation with fresh stores and unlimited
quota. Numbers include real sync operations and host filesystem effects.
No Android guest was run.

### Synthetic VFS API

1024 files of 512 bytes, each created, written, synced and closed, followed
by a 32 MiB sequential file written in 64 KiB chunks and synced. The live
file counts exclude SQLite and its sidecars.

| Inline bytes | Cache | Small time (s) | Files/s | Bulk time (s) | Bulk MiB/s | Live files after small / bulk |
|---:|---|---:|---:|---:|---:|---:|
| 0 | HostMapped | 8.224271 | 124.51 | 0.098900 | 323.56 | 1024 / 1025 |
| 4096 | HostMapped | 0.211045 | 4852.04 | 0.101628 | 314.87 | 0 / 1 |
| 4096 | Software | 0.187763 | 5453.70 | 0.442438 | 72.33 | 0 / 1 |
| 0 | Software | 4.311784 | 237.49 | 0.406286 | 78.76 | 1024 / 1025 |

### Alpine guest

Each small-file phase creates 512 files of 512 bytes, syncs, and validates
the count. The bulk phase writes 32 MiB with BusyBox dd and syncs, and a
separate process verifies persisted data and sizes. Durations and calculated
rates are end-to-end host wall time, including startup, guest workload,
sync and teardown; the guest dd rate alone does not include the final sync.

| Inline bytes | Cache | Small time (s) | Files/s | Bulk time (s) | Bulk MiB/s | Guest dd MiB/s (pre-sync) | Live files after small / bulk |
|---:|---|---:|---:|---:|---:|---:|---:|
| 0 | HostMapped | 2.835110 | 180.59 | 0.340981 | 93.85 | 923.81 | 512 / 513 |
| 4096 | HostMapped | 0.393947 | 1299.67 | 0.370857 | 86.29 | 813.98 | 0 / 1 |
| 4096 | Software | 0.390437 | 1311.35 | 1.450063 | 22.07 | 1114.32 | 0 / 1 |
| 0 | Software | 2.431324 | 210.58 | 0.884867 | 36.16 | 1260.74 | 512 / 513 |

All 12 matrix phases passed. Inlining eliminated all external small-file
payloads in both workloads. The synthetic durable small-file rate increased
about 39x with HostMapped, and Alpine end-to-end small-file rate increased
about 7.2x. Native HostMapped bulk performance was close to the external-only
control (about 2.7% lower in the synthetic test). Software bulk writeback was
slower in both workloads, particularly end-to-end sync; the high unsynced dd
rate is not durable throughput. These measurements support 4096 + Auto as
the Native default; the Browser adapter can choose Software independently.

Reproduce with fresh output directories:

```sh
dotnet run --project Podish.Benchmarks -c Release -- --silkfs-matrix /absolute/new-synthetic-run
python3 tests/storage/silkfs-native-matrix.py \
  --dotnet /path/to/dotnet --cli /path/to/Podish.Cli.dll \
  --image IMAGE --out /absolute/new-alpine-run
python3 tests/storage/native-quota.py \
  --dotnet /path/to/dotnet --cli /path/to/Podish.Cli.dll \
  --image IMAGE --out /absolute/new-quota-run --format silkfs
```
