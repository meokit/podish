# Native Alpine persistent storage stress and profile — first pass

> Historical baseline: Phase B removed the separate portable volume format.
> Current Native and Browser data volumes use [unified SilkFS](silkfs-unification-phase-b.md).

Baseline: integrated storage prototype `10c95cdc`, opt-in portable
volume instrumentation `14222b9c`. **Alpine 3.22.0 ARM64**, not Android.
These are matched small, bounded diagnostic workloads, not a throughput
claim for arbitrary devices or a certified crash-consistency suite.

## Reproduction

Use the repository-pinned .NET 12 preview SDK and build the CLI. The
original integrated branch's unchanged native CPU library was reused in
this trial. The guest is a separately prepared OCI image with a real
static ARM64 executable; no synthetic guest filesystem implementation
is substituted.

```sh
zig cc -target aarch64-linux-musl -static -O2 -Wall -Wextra -Werror \
  tests/storage/alpine-storage-stress.c -o /tmp/alpine-storage-stress

python3 tests/storage/prepare-alpine.py alpine-minirootfs-3.22.0-aarch64.tar.gz \
  /tmp/alpine-stress.tar \
  --sha256 74eaa1f80aceb35a69f26a7772cd22848a51921323a32b2ae057b2a4c8188fd5 \
  --probe /tmp/alpine-storage-stress
# Import into a disposable work directory with the CLI:
podish import /tmp/alpine-stress.tar localhost/alpine-storage-stress:3.22.0
# Set IMAGE to the resulting prepared OCI image directory.

python3 tests/storage/native-stress.py \
  --dotnet /path/to/dotnet --cli /path/to/Podish.Cli.dll \
  --image IMAGE --out /path/to/new/native-stress-run \
  --persistent-unlimited
```

The harness requires macOS's `/usr/bin/time -lp` for process wall/user/sys
times, peak RSS and footprint; it uses Python's monotonic clock for the
higher-resolution host elapsed measure. CPU/RSS measurements include
emulator startup/mount/teardown; guest monotonic operation timings exclude
these phases. `st_blocks*512` and file lengths describe the backing
directory after each process, not a real disk write counter. The CPU
and RSS metrics are whole-host-process resource usage, not guest memory
or a storage-only CPU cost.

The runner uses bounded workload sizes and timeouts and creates a new
trial directory for each format/size. It never modifies the shared image or
other worktrees. Crash trials create a private process session, wait for a
known durable guest ACK and armed marker, then kill **only** that owned
process group after 5 ms or 70 ms. Results record the raw markers and host
return code; hard-kill timing is approximate and does not prove crash
injection at a specific storage instruction. Every post-crash read verifies
all earlier durable files, not just a volume marker.

## Workload

Each format uses the same image, one vCPU, and the same deterministic byte
patterns; phases are distinct emulator processes mounting the same volume.
Small and large tiers are respectively 256/2048 files of 512 bytes in
nested directory groups, and an 8/32 MiB regular file.
`persistentfs` is exercised with a 128 MiB quota (not reached by the main
stress workload) and without quota; SilkFS does not have the new quota
mechanism. The additional unlimited portable run is a performance control,
not a separate implementation.

- Populate small-file tree with deterministic content, selected UID/GID,
  mode and binary xattrs; sync.
- Sequential 64 KiB writes and fsync; uniquely permuted 4 KiB page
  updates over 25% of the file and fdatasync; dirty 1/8 of pages with
  MAP_SHARED, msync and fsync. Verify every byte after reopening.
- Repeatedly overwrite one 4 KiB hot page 64 times, separately with
  fsync every 32 writes or every write; record each fsync latency.
- Rename/delete/link/symlink portions of the tree, including repeated
  open-unlink-read-close sequences, then sync. Verify path absence,
  directory counts, inode identity, link count, modes, ownership/xattrs,
  all retained small-file bytes and all large-file bytes.
- Two process-kill/recover iterations per configuration. Each crash
  phase creates and explicitly syncs a distinct deterministic durable
  file, publishes an ACK, then begins rewrites/fsync of a separate
  volatile file. Recovery checks all previous durable files and entire
  tree/block/hot workloads. The final volatile contents are intentionally
  **not** part of the durability oracle.
- Separate 256 KiB quota fill across 64 files; hardlinks do not multiply
  quota, open-unlinked file remains charged, releasing the last FD
  permits reuse. Reopen with 128 KiB quota, verify existing bytes remain,
  deny growth, remove prior files and fill reclaimed space.

## Actual observations

macOS 27.2.1, Apple M5 Max, 64 GiB, .NET preview pinned by the repo,
one run per matrix cell, executed while other agents worked independently.
Official input SHA256 above was checked. Prepared stress TAR SHA256:
`11739f608e736c86500e6a98f3077775cc0ed19eb2d687815c1ad05d4277782d`;
compiled guest SHA256:
`a51b75b6d35f17f98191412da2f286f3a38ade5488debd9bc8233102df0d35b5`.

**62/62 bounded phases passed**, including 12 process-kill and 12 corresponding
recovery phases. All previously acknowledged durable data and deterministic
namespace and file contents passed the post-kill oracle. This is meaningful
process-crash evidence, not power-loss or arbitrary partial-media write
testing. Two additional actual quota fill/shrink phases passed with ENOSPC
and retained open-unlinked accounting. No Android was started.

### Whole invocation cost, large tier

Milliseconds, measured host wall time including startup and teardown;
allocated bytes below are from the final post-churn `verify` phase.

| Phase | SilkFS | portable + quota | portable unlimited |
|---|---:|---:|---:|
| Populate 2048 small files | 731 | 414 | 419 |
| 32 MiB sequential/random/mmap | 628 | 1132 | 625 |
| Hot page 64 rewrites, sync every 32 | 294 | 361 | 365 |
| Hot page 64 rewrites, sync every 1 | 531 | 1190 | 1297 |
| Namespace churn | 501 | 348 | 360 |
| Verify all retained data after remount | 685 | 634 | 682 |
| Maximum RSS observed in non-killed phases (MiB) | 184.1 | 162.0 | 161.2 |
| Backing allocated after churn/remount (MiB) | 38.84 | 49.25 | 48.67 |

For example, large I/O invocation CPU user+sys was 0.53/1.03/0.54 s,
respectively; RSS was 150.1/162.0/161.2 MiB. The total 62-phase
wall interval sum was 30.3 s (not a simultaneous multi-device benchmark).

### Guest operation timings (large tier, ms)

| Operation | SilkFS | portable + quota | portable unlimited |
|---|---:|---:|---:|
| Create 2048 files + sync | 445.45 | 135.50 | 80.43 |
| Sequential writes + fsync | 209.31 | 535.69 | 205.86 |
| Random-page writes + fdatasync | 70.94 | 185.88 | 59.67 |
| Dirty mmap + msync + fsync | 73.93 | 117.33 | 111.38 |
| 64 rewrites / fsync every 32 | 26.69 | 59.53 | 54.25 |
| 64 rewrites / fsync every 1 | 243.09 | 899.26 | 929.22 |
| Namespace churn + sync | 213.70 | 68.59 | 76.67 |
| Read/verify entire small tree | 174.02 | 52.72 | 53.72 |
| Read/verify large block file | 257.38 | 266.20 | 307.33 |

The comparison is descriptive, not statistically robust: one run,
shared host load, caches and allocation histories differ. It does not
establish that one format is generally faster or that two durability
implementations have identical guarantees. Per-write fsync latency (64
samples) large tier p50/p95: SilkFS 3.624/4.103 ms, portable+quota
12.892/18.123 ms, portable unlimited 13.468/18.794 ms.

## Portable volume adapter counters

Opt in through `PODISH_STORAGE_PROFILE=1` on Native or
`PersistentIndexedSuperBlock.Open(..., enableProfile: true)`.
`GetProfileSnapshot()` returns counters for that mount; normal teardown
emits a `PODISH_VOLUME_PROFILE` line (no paths or file data). Timings
count actual calls through the logical byte-store adapter. Successful
bytes requested, not filesystem/device write amplification, host cache
flushes or NVMe media bytes; counters on a failed partial write cannot
describe unknowable persisted partial bytes. Commit time includes
serialization, allocation, payload writeback and underlying flush time;
subcomponents are nested and must not be summed into total elapsed.
Profiling is disabled by default; the opt-in counters have low but
nonzero measurement overhead. Killed processes do not get a final
profile report.

| Portable + quota | Guest write bytes | Commits | Flush calls | Metadata written MiB | Payload written MiB | Adapter total / guest bytes |
|---|---:|---:|---:|---:|---:|---:|
| Small 256-file setup | 0.125 MiB | 3 | 8 | 0.059 | 1.000 | 8.48x |
| Small hot batch | 0.250 MiB | 3 | 9 | 0.160 | 0.008 | 0.67x |
| Small hot every | 0.250 MiB | 65 | 195 | 3.473 | 0.250 | 14.96x |
| Large 2048-file setup | 1.000 MiB | 3 | 8 | 0.472 | 8.000 | 8.47x |
| Large block I/O workload | 44.000 MiB | 6 | 18 | 1.980 | 52.000 | 1.23x |
| Large hot batch | 0.250 MiB | 3 | 9 | 0.990 | 0.008 | 3.99x |
| Large hot every | 0.250 MiB | 65 | 195 | 21.460 | 0.250 | 86.90x |

Header writes are included in the adapter total ratio, though omitted
from the separate MiB columns. Commit counts include guest startup
initialization where applicable and teardown commits. Hot batch's ratio
below 1 on small tier is expected: the 32 overwrites of one page
coalesce, rather than each producing durable payload writes.

Large per-write fsync phase spent 881.39 ms in commits, including
659.06 ms in adapter flush and 102.03 ms in metadata serialization.
Complete tree/extent serialization scales with reachable metadata:
the final single-read-only verify commit writes 0.291 MiB metadata
despite no modified payload; each large hot fsync rewrites roughly
0.33 MiB metadata. At 64 sync calls that is ~21.46 MiB, even though the
hot file occupies one 4 KiB page.

The current quota accounting scans all tracked file inodes for each
write/resize check. The large I/O workload recorded **12,800 quota scans,
442.34 ms** (0 scan calls with quota disabled); the same file I/O host
wall time was 1.132/0.625 s with/without quota. This is much more actionable
than extrapolating host wall time alone. Large small-file setup recorded
2048 scans / 52.71 ms versus 0 unlimited. The analogous small IO run
recorded 3200 scans / 25.37 ms, consistent with an O(tracked inodes)
query cost.

The portable data store's high-water allocation does not shrink after
churn. 512-byte files each occupy a 4 KiB physical payload block in this
format, and COW temporary page versions and contiguous metadata extent
allocation add overhead. Do not treat backing high-water size as logical
guest quota or promised storage space.

### Optimization candidates (not implemented in this stage)

1. Incrementally maintain used logical file bytes in the portable inode
   lifecycle, with size-change/finalize accounting and audit tests for
   sparse growth, hardlinks, mmap, truncate and open-unlinked semantics.
   This avoids repeated O(n) quota scans.
2. Replace whole-tree/page-index serialization with incremental
   metadata transactions or changed-node index pages; preserve
   atomic crash checkpoint semantics. Avoid redundant clean teardown
   checkpoints if metadata, payload and namespace provably unchanged.
3. Reduce flush count only with an explicit verified crash-consistency
   protocol; do not simply remove durable header retirement/publication
   flushes. Batch application operations where its own semantics allow.
4. Investigate small-file packing and offline compaction/free-block
   reuse; physical low-space safeguards and statfs capacity contract
   must be handled separately from logical file quota.

The profile does not justify changing any durability or quota semantics
in this pass.

## Evidence

Raw artifacts were retained in scratch, not committed; they contain
only synthetic Alpine test data:

- `/private/tmp/podish-storage-fuse-stress.fCb7D9/native-stress-results/`
  contains `results.json`, `results.csv`, per-invocation command JSON,
  stdout/stderr logs with guest markers, rusage, adapter counters, and
  trial stores.
- `native-fixture/` in the same parent directory contains the prepared
  immutable Alpine stress image.
- `native-profile-build.log` and `native-profile-tests.log` in that
  parent contain the actual managed build (success) and
  **9/9** persistent-volume unit tests (including counters matched to
  adapter writes/flushes).
- No Android, FUSE daemon or user-file tests were performed in this
  Native storage-profile worktree; FUSE and browser stress are handled
  by their distinct parallel worktree tasks.
