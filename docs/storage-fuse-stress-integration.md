# Storage and guest FUSE integration: Alpine validation and profiles

> Historical baseline: Phase B removed the separate portable volume format.
> Current Native and Browser data volumes use [unified SilkFS](silkfs-unification-phase-b.md).

Baseline: `10c95cdc` (independent data volume + immutable LayerFS/TAR image).
This integration is a separate experimental branch, not a deployment or a
merge into main. Native and Browser use the same guest VFS FUSE transport.
The test guest is Alpine 3.22.0 ARM64; **no Android boot or vold/MediaProvider
validation** was performed.

## Architecture

```
read-only system: image manifest -> TAR/LayerFS -> guest root
                                                  |
guest client -> VFS -> /mnt/fuse -> FuseConnection -> /dev/fuse
                                                  |
                                    real guest libfuse3 daemon
                                                  |
                                    /data/fuse-backing
                                                  |
                           independent persistentfs volume
                           Native file | Browser OPFS
```

FUSE requests suspend their guest callers and wake them at matched replies;
the daemon runs on the same guest scheduler. No host FUSE daemon or host
kernel mount is required. The FUSE daemon's backing data persists; the
connection and mount are recreated for each boot. The immutable system
image cache is independent of device data. Android permission policy remains
outside this engine implementation.

## Actual validation

Alpine official signed fuse-common, fuse3, fuse3-libs and fuse3-dev packages
were checked with stock `apk verify`. The actual libfuse3 3.16.2 daemon
negotiates protocol 7.31, max_write=131072. Fixture and client source are
under `tests/storage/fuse/`; separate device ABI tests are in
`tests/storage/fuse-abi/`.

| Test set | Native | Browser |
|---|---:|---:|
| Real mount, namespace, metadata/xattrs, mapped reads and private COW, UID DAC, local locks, forwarded statfs, stress, concurrent clients, daemon death, persist write/read | 12/12 | 12/12 |
| /dev/fuse poll, epoll LT/ET/ONESHOT, clone descriptor, libfuse shared-fd/clone-fd multithreading | 7/7 | 7/7 |
| Streamed asynchronous mapping/read, independent-task progress, cancellation | -- | 4/4 |
| Targeted managed regressions (filesystem, mount, volume, fd, mappings) | 161/161 | -- |
| Backing volume stress / crash recovery (separate baseline runs) | 62/62 | see Browser report |

Four guest threads and four simultaneously outstanding callbacks were
observed in both real libfuse multithread modes on both platforms, including
successful CLONE without fallback. This is cooperative guest concurrency,
not physical SMP validation. Both platform runs check actual guest exit
status plus mount/daemon/teardown markers. Native and Browser each ran a
separate four-client test (512 small files and 4 MiB bulk total).

Shared read-only mappings refault after local daemon-mediated writes;
private COW works after closing the original fd and does not modify bytes
in the backing file. Local fcntl/flock conflict tests pass, but daemon
forwarded advisory-lock opcodes are not claimed. STATFS reflects the
daemon result, not evidence that the independent capacity-contract project
has been deployed.

**Explicit negative result:** writable FUSE MAP_SHARED was rejected with
EOPNOTSUPP in the Native v6 test; the `mapped` probe remains available by
explicit request, rather than being part of the supported default suite.
See [the async mapping writeback boundary](async-file-mapping.md) for the
required correctness work. The currently supported subset is documented in
[guest FUSE storage](guest-fuse-storage.md).

## FUSE performance observations

Guest CLOCK_MONOTONIC timings, seconds, 128 small files (create, read,
rename, unlink) and 1 MiB bulk. Same v7 image and test client, same final
native artifact or Browser publish, separate disposable volumes. One
observation per cell; Native FUSE and direct control include opt-in host
profiling. Not a cold boot metric or statistically controlled benchmark.

| Platform | Small direct | Small FUSE | Bulk direct | Bulk FUSE |
|---|---:|---:|---:|---:|
| Native | .017655 | .300141 | .021439 | .081264 |
| Browser | .119795 | 1.639905 | .094365 | .481390 |

Four concurrent client stress wall times including process/worker startup
and teardown: Native 1.353s, Browser 10.009s. Individual guest small-file
times ranged .708–.743s / 6.737–6.786s respectively. Each client verified
file contents. The Browser run uses a real Chromium WASM publish, not a
native stand-in.

Native `PODISH_FUSE_PROFILE=1` on the v7 single-client stress reports:

| Opcode | Sent | Mean matched RTT (µs) |
|---|---:|---:|
| LOOKUP | 770 | 76.39 |
| GETATTR | 643 | 74.80 |
| READ | 768 | 45.41 |
| WRITE | 384 | 59.40 |
| FLUSH | 257 | 53.33 |
| RELEASE | 257 | 85.82 |
| FORGET | 513 | no reply |
| FSYNC | 1 | 19459.50 |

Peak pending=2, queued=2. LOOKUP negative results (257 errors) are expected
from path probes. RTT covers queue-to-reply, including daemon execution and
scheduling, not a clean CPU decomposition. The Browser WASM artifact
preceded the optional Native FUSE profile commit; it includes the functional
FUSE code and the same guest operation timings, but no per-op Browser
histogram was collected. The aggregate result suggests repeated metadata
lookups and scheduler RPCs merit attention, rather than treating the bulk
copy path alone as the bottleneck.

## Underlying volume and image cache profiles

These tests were run independently on the original integrated storage
baseline, not through the FUSE mount. See the detailed reproducible reports:
[native persistence](native-storage-stress-profile.md),
[browser persistence and cache](browser-storage-stress-profile.md).

* Native: 256/2048 small files, 8/32 MiB block data, random writes, shared
  mmap through backing filesystem, sync, churn, quota, 12 abrupt owned
  emulator process kills and 12 recoveries. Previously ACKed durable bytes
  verified. The 32 MiB workload with quota took 1.132s host wall vs .625s
  unlimited. 12,800 quota scans consumed about 442ms. A 64-fsync hot-page
  workload wrote 21.46 MiB metadata for .25 MiB application writes
  (86.90x total adapter write amplification). Batch sync substantially
  reduced metadata bytes. These are adapter counters, not physical media
  write measurements.
* Browser: actual worker kill/reopen and on-disk Chromium profile close/
  relaunch verified persistence. The 32 MiB / 1024-file workload took
  28.124s initial write, 5.858s recovery; 64 individual fsyncs took
  20.279s. Logical quota grow/shrink passed; backing file high-water bytes
  do not shrink automatically. Real CDP samples exist, but stripped WASM
  symbols limit managed attribution.
* Browser TAR cache (artificial 30ms request delay, 4 MiB/s aggregate
  fixture body limit): cache-off warm 5.65–5.79s with 45 TAR requests;
  demand-cache warm 1.23–1.38s with zero TAR requests; full preload warm
  1.25–1.37s with zero TAR requests. Demand cold 2.67–2.81s, full preload
  cold 3.75–3.89s. A 2 MiB cache pressure case shows eviction/thrashing
  and refuses an infeasible full preload. This evidence supports persistent
  caching; full preload transfers the entire image and is not always the
  fastest cold policy.

## Remaining decisions / full Linux FUSE acceptance gates

This is not exhaustive FUSE ABI compatibility or Android external-storage
acceptance. Prioritize the following before enabling a production Android
storage contract:

1. Implement bounded generic asynchronous dirty-page snapshots with page
   identity/generation, ordered writeback, error propagation and durable
   barriers; integrate reclaim, munmap, fsync, msync, process exit and
   truncation. Only then enable writable MAP_SHARED for guest-served mounts.
2. Implement daemon invalidation/notification and INTERRUPT, negotiate
   cache hints and extensions only with demonstrated semantics, and test
   daemon-originated mutations. Preserve reference lifetimes and improve
   throttling/FORGET under pressure. Cover mount lifecycle and cancellation.
3. Qualify remaining syscall, locking, inode permission and mount flags
   against Linux; see the detailed ABI matrix. Keep Android scoped storage
   and SELinux policies intact; eventual separate real Android acceptance
   must cover vold, MediaProvider, app identity, users and external storage.
4. Optimize the measured backing volume bottlenecks (incremental quota
   accounting, metadata checkpoint/journal amplification, compaction) with
   crash-recovery and quota regression gates. Profile FUSE path lookup
   caching with correct invalidation; do not trade consistency for speed.
5. Larger long-duration and real multi-vCPU tests, fault injection including
   partial writes, and Browser symbolized CPU profile remain unqualified.

## Reproduce / locate evidence

Build CLI and Browser at the experimental branch; prepare a disposable
Alpine fixture using `tests/storage/fuse/prepare-libfuse-fixture.py` and
a guest-architecture libfuse3-linked daemon plus client. The script checks
runtime APK hashes; verify official APK signatures separately. Import the
fixture as an OCI image and use the following runners:

```sh
PODISH_FUSE_PROFILE=1 PODISH_STORAGE_PROFILE=1 python3 tests/storage/fuse/native-libfuse.py \
  --dotnet /path/to/dotnet --cli /path/to/Podish.Cli.dll \
  --image /path/to/prepared/image --out /path/to/new/native-trial
python3 tests/storage/fuse/browser-libfuse.py \
  --wwwroot /path/to/published/wwwroot --image /path/to/prepared/image \
  --out /path/to/new/browser-trial
# For a matched backing control: append --direct --phase stress and use a new output directory.
# The unsupported writable shared mapping probe: --phase mapped
```

Raw trial files (disposable local artifacts, not checked into Git):
`/private/tmp/podish-storage-fuse-stress.fCb7D9/`,
specifically `verified-native-fuse-final/`, `verified-browser-fuse-mapped/`,
`verified-native-fuse-final-direct/`, `verified-browser-fuse-final-direct/`,
`verified-native-fuse-mapped/mapped/guest.log`, `final-regression.log`,
`native-stress-results/` and `browser-fuse-mapped/wwwroot`. Device MT logs
are under `/private/tmp/podish-fuse-abi.qp9IfL/{native-expanded,browser-expanded}`.
Separate Browser volume/cache artifact details are in its profile report.
