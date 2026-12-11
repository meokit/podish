# SilkFS unification Phase C

## Storage contract

Phase C adds an **opt-in separated-storage Android profile** rather than
changing the compatibility defaults of existing Android or Linux launches.
An Android profile without a data volume still uses the temporary overlay.
A native Android launch with `--android-binder --fs-backend layerfs
--data-volume /absolute/store:/data` uses the independent SilkFS store.
`android-run` accepts the same native volume and an optional
`--data-quota-bytes N` and resolves the backend to layerfs. The v1 portable
JSON adds optional `dataVolumeId`, `dataQuotaBytes`, and `externalStorage`
members; existing six-field profiles remain valid. The portable profile
does not contain host paths. Native persistent profiles require explicit
host volume selection; Browser profiles use their volume ID as the OPFS
lease key. Quota 0 means unlimited; no statfs capacity constants changed.

Before guest init, the merged immutable image index receives any missing
mountpoint placeholders in memory. Empty boot directories are mounted on
tmpfs with the image's directory ownership and mode: `/acct`, `/apex`,
`/cache`, `/config`, `/data_mirror`, `/debug_ramdisk`, `/linkerconfig`,
`/metadata`, `/mnt`, `/storage`, `/tmp`, `/run`, `/ipc`, and
`/second_stage_resources`. The stock ReDroid index has an empty `/apex` and
flattened packages under `/system/apex`; the guest activates them by bind
mounting into writable `/apex`. Nonempty boot directories (including a
prepopulated /data) are rejected rather than obscured. Standard /dev and
/proc mounts remain. Prepared static `/sys/fs/fuse/connections` entries
remain visible; the runtime does not implement a dynamic fusectl sysfs
hierarchy.

LayerFS is intrinsically read-only, including its bind clones and remount
requests, not merely labelled read-only in /proc/mounts. Existing mountpoints
return EEXIST for mkdir on a read-only parent so `mkdir -p /data/media/0`
works from Bionic. Namespace unmount releases precisely its mount's
superblock reference. A normal unmount still conservatively checks active
inodes across a shared superblock; diagnostic bind aliases use standard
lazy detach while the independent /data mount remains active.

Cold-boot QA exposed a previously latent SilkFS namespace problem: a
nested directory could have a persisted SQLite dentry without a hydrated
entry in the runtime cache. Repeating mkdir on such a name could replace
the persisted dentry and strand its former children. Creation, link and
special-node operations now check the authoritative metadata under the
same metadata-session gate; rmdir and rename-over-directory check an
indexed existence query before deleting a directory. Rename of two
names for the same inode is a no-op. The cold nested namespace regression
reopens the repository, attempts duplicate creation and nonempty
removal/rename, and verifies the original inode and contents across
another reopen. No schema or quota contract changed; pre-existing
detached data in a previously damaged store is not silently deleted.

Browser's worker validates/leases the OPFS ID before calling the persistent
Android export. Both roots use layerfs as the indexed TAR reader; Browser
sets readOnlyRoot and the same boot-mount layout as native. SQLite, inline
threshold, software page cache, external payload handles and volume lease
are the Phase B implementation. No guest storage goes in the profile JSON
or in the image cache. Browser stops dispose the volume; abrupt worker
termination releases the OPFS lease and recovery uses SQLite WAL.

## External storage modes and security boundary

The optional portable `externalStorage: "guest" | "bind" | "fuse"` selects
guest default (no new boot argument) or emits
`androidboot.podish_external_storage=bind|fuse`. The updated vold source
patch gates its existing direct-bind and UID-specific app directory setup
on this property (default bind for backwards compatibility), binds the
user alias if it is not already propagated, and leaves the stock FUSE
branch selected by "fuse". The patch was dry-run applied to the copied
pinned source; the fixture's stock vold binary is **not** a rebuilt vold
or proof of Android MediaProvider / APK scoped-storage parity. The
existing missing-fuse-connections patch handles missing directory only;
no kernel permission bypass or synthetic sysfs connection behavior was
added. Real direct bind and real guest FUSE are tested with isolated
diagnostic directories, current UID/GID mode checks, and default_permissions.

## FUSE optimization

* Actual positive entry and attribute leases use monotonic reply timestamps,
  seconds/nanoseconds from protocol v7.31, and caller FSUID/FSGID/TGID.
  Zero TTL disables cross-attempt caching, including the existing libfuse
  dynamic tests. Dentry leases are weak-keyed; local namespace and attribute
  mutations invalidate them, and mappings retain existing invalidation/COW
  behavior. No negative cache or unsolicited daemon notification support
  was invented. File-handle getattr stays remote.
* Request and temporary reply packets and write staging use bounded
  ArrayPool buffers with explicit lengths; header zeroing prevents stale
  credentials and pending replies own their data. Queued requests have a
  64 MiB logical byte budget in addition to the 1024-request bound.
* INIT advertises BIG_WRITES and MAX_PAGES, limits to the daemon's
  negotiated pages/max_write and mount max_read, capped at 1 MiB. Legacy
  replies without MAX_PAGES stay at 128 KiB. Larger readv batches retain
  async destination-page resolution, partial-read and shared-position
  semantics, rather than a single unsafe guest-memory copy.
* FUSE requests and replies opt into urgent scheduler IPC waits. Completion
  settles the owned operation on the scheduler thread and enqueues the
  actual async continuation once (no inline guest code or scheduler
  reentry), instead of queueing an intermediate event then another
  continuation. Urgent ingress uses the existing SMP stop flag/dispatch
  budget, and keeps normal signal/retirement and foreground-latency rules.
  The dual-SMP Release gate also exposed the pre-existing unnecessary
  empty retired-FD list allocation in exec close-on-exec. Range changes
  now allocate a list only when a descriptor is actually retired.
* FUSE backing-file passthrough was investigated but deliberately not
  implemented. The current protocol is 7.31, no negotiated passthrough
  capability/backing FD registration or safe daemon authorization contract
  exists. Bypassing daemon I/O would change permissions and invalidation,
  so both real paths remain ordinary bind or ordinary FUSE.

## Reproducible real Android QA

Use a **copied** prepared ReDroid ARM64 image with the init compatibility
layer. `tests/android/prepare-separated-storage.py --image COPY/image.json
--out NEW_IMAGE --ndk-clang /path/to/aarch64-linux-android33-clang` appends a
diagnostic init action and static Bionic probe binaries in a new image.
It does not modify the copied base. The diagnostic action runs on
post-fs-data after flattened APEX activation and real init-created data
directories. It verifies the immutable image, ephemeral boot dirs, media
markers, a private diagnostic marker under /data/data (UID/GID 10001,
mode 0600) through the real /data/user/0 bind alias, and both exact
/data/media/0 aliases. It then measures identical file workloads
with direct binding and a bounded real Bionic FUSE daemon using TTL 0 and
TTL 1 second. It tests mmap reads/COW, open rename/unlink, locks and mode
checks with separate guest UIDs. No installed app directory permissions
are modified; ownership and mode changes apply only to the probe's
isolated diagnostic paths.

Native: `PODISH_FUSE_PROFILE=1 dotnet run --project
tests/android/StorageBootProbe -c Release -- NEW_IMAGE NEW_OUTPUT`.
Browser: `python3 tests/android/browser-separated-storage.py --wwwroot
PUBLISHED_WWWROOT --image NEW_IMAGE --out NEW_OUTPUT`.
The host waits for a guest kmsg result after sync, stops through the normal
runtime session controller (container-wide writeback and disposal), and
starts a fresh runtime/worker on the same volume. This is **early-boot
cold restart**, not a full Android framework boot_completed or
sys.powerctl clean OS shutdown claim. The two boot markers validate
independence and persistence, including guest media. The Browser test
uses a real OPFS volume and the same Android profile entry as the UI.

## Measurements and verification

Results are recorded in [silkfs-unification-phase-c-results.json](silkfs-unification-phase-c-results.json), with individual measured trials and per-op profiles. Raw logs and copied fixtures are retained in the ignored `artifacts/silkfs-phase-c/` directory. The comparisons were run on the same Darwin ARM64 host; browser runs used real Chromium with fresh contexts and exclusive OPFS volumes. No shared fixture image was edited.

### Alpine/libfuse Phase B versus Phase C

The pre-change Native baseline was captured with `PODISH_FUSE_PROFILE=1`; the Browser baseline was repeated with the unchanged Phase B Wasm binary and a profiling-only change to its copied JS bootstrap. Phase C and Browser baseline numbers below are medians of three sequential trials. Native Phase B is one pre-change trial. The libfuse daemon sets entry/attribute TTL to **zero**, so this comparison isolates batching, allocation/IPC changes and ordinary storage work, not TTL caching. The direct workload before Phase C addressed `/data/fuse-backing`; the Phase C direct script places the same data and client behind a real bind mount.

| Platform | Path | Stress wall (s) | Concurrent wall (s; 4 clients) | Guest small-file workload (s) | Guest 1 MiB write/read (s) |
|---|---|---:|---:|---:|---:|
| Native | Phase B FUSE | 0.609 | 1.425 | 0.209 | 0.073 |
| Native | Phase C FUSE | 0.611 | 1.338 | 0.214 | 0.069 |
| Native | Phase C bind | 0.484 | — | 0.070 | 0.154 |
| Browser | Phase B FUSE | 1.968 | 5.779 | 1.223 | 0.082 |
| Browser | Phase C FUSE | 1.973 | 5.594 | 1.228 | 0.065 |
| Browser | Phase C bind | 1.412 | — | 0.902 | 0.029 |

Single-client zero-TTL wall time is effectively unchanged. Concurrent wall time improved ~6.1% Native and ~3.2% Browser; the bulk part of the workload benefits even when metadata TTL is zero. Storage transactions and guest startup dominate much of the wall time. The pre-change direct-backing wall times were 0.399 s Native and 1.273 s Browser; they were not actual bind mounts and are not used to assert a bind speedup. The measured direct path is substantially cheaper for hot metadata (below).

Per-op `sent / mean roundtrip μs` (means include daemon execution and storage latency, not just scheduler overhead):

| Platform / phase | LOOKUP B → C | GETATTR B → C | READ B → C | WRITE B → C |
|---|---:|---:|---:|---:|
| Native stress | 770 / 42.38 → 770 / 39.18 | 643 / 71.79 → 643 / 74.70 | 768 / 28.25 → 384 / 29.82 | 384 / 100.76 → 384 / 109.13 |
| Native concurrent | 5648 / 128.67 → 5648 / 131.87 | 2573 / 164.83 → 2573 / 181.38 | 3072 / 82.11 → 1536 / 144.50 | 1536 / 321.64 → 1536 / 289.87 |
| Browser stress | 770 / 100.32 → 770 / 96.40 | 643 / 492.98 → 643 / 500.57 | 768 / 54.18 → 384 / 63.16 | 384 / 67.60 → 384 / 65.59 |
| Browser concurrent | 5648 / 652.81 → 5648 / 697.66 | 2573 / 1861.57 → 2573 / 1844.06 | 3072 / 261.82 → 1536 / 216.21 | 1536 / 299.27 → 1536 / 295.03 |

The older async vector-read helper split requests at every destination page boundary, including unaligned 4 KiB buffers. The new FUSE read path halves READ requests in this unchanged workload (768 → 384 single client; 3072 → 1536 four clients), with the same data and errno checks. Mean per-request latency can increase because a request covers more bytes. Metadata lease caching is intentionally absent in this zero-TTL comparison. Two-vCPU Native libfuse stress and concurrent also pass (1.175 s / 1.686 s in the verified run); SMP is a correctness gate, not claimed as a universal speedup.

### Actual ReDroid Bionic direct-bind / FUSE comparison

Both Native and Browser cold boots ran the direct alias, TTL=0 FUSE, and TTL=1 second FUSE workloads in that order. All are Phase C runs; the Phase B unoptimized baseline is the Alpine test above, not a nonexistent Phase B persistent Android profile. The raw Bionic probe uses the real `/dev/fuse` protocol and regular files in the diagnostic subdirectory. It is not the Android MediaProvider implementation. The figures are medians of the two committed-source diagnostic boots. The 1 MiB and 4 MiB rates count the payload size once even though each is both written and verified by reading (not a physical-disk throughput claim). The small workload creates, writes, stats, renames, reads and unlinks 128 files; the hot metadata workload is 640 stats plus five directory scans.

| Platform | Path | Small 128 files (ms) | 1 MiB payload MiB/s | Hot metadata (ms) | Hot metadata ops/s | 4 MiB payload MiB/s |
|---|---|---:|---:|---:|---:|---:|
| Native | Direct bind | 50.47 | 16.2 | 1.54 | 417611 | 74.8 |
| Native | FUSE TTL 0 | 127.82 | 32.9 | 25.68 | 25114 | 105.1 |
| Native | FUSE TTL 1 s | 87.11 | 19.3 | 6.28 | 102707 | 61.4 |
| Browser | Direct bind | 1488.44 | 96.4 | 8.29 | 77781 | 206.7 |
| Browser | FUSE TTL 0 | 1461.98 | 29.3 | 114.09 | 5654 | 152.8 |
| Browser | FUSE TTL 1 s | 1060.39 | 31.6 | 24.86 | 25940 | 221.1 |

With identical Bionic requests and permissions, TTL=1 reduced LOOKUP from 1686 to 787 (53%) and GETATTR from 1565 to 659 (58%) in each boot; hot metadata was ~4.1× faster Native and ~4.6× faster Browser versus TTL=0. Direct bind still avoids all FUSE roundtrips and is the fastest hot metadata path. Native bulk and Browser small-file times vary with ordering, cache warmth and durable storage cost; this small probe is not a claim of universal throughput superiority. Both daemons negotiated `max_write=1048576` with MAX_PAGES. A 1 MiB user read no longer requires 256 per-page FUSE requests.

| Bionic platform | TTL | LOOKUP sent / mean μs | GETATTR sent / mean μs | READ sent / mean μs | WRITE sent / mean μs |
|---|---|---:|---:|---:|---:|
| Native | 0 | 1686 / 20.16 | 1565 / 30.30 | 398 / 14.08 | 521 / 85.84 |
| Native | 1 | 787 / 19.15 | 659 / 49.75 | 398 / 11.11 | 521 / 180.25 |
| Browser | 0 | 1686 / 79.15 | 1565 / 415.33 | 398 / 46.17 | 521 / 61.00 |
| Browser | 1 | 787 / 66.10 | 659 / 752.93 | 398 / 25.87 | 521 / 48.48 |

Native and Browser each passed boot 1 and boot 2, including the reopened media marker visible through both binding aliases, the private app-directory diagnostic file and UID/GID/mode, and the absence of the previous /cache marker. Browser whole-session wall times including stop: 19.884 s and 18.559 s. Both paths ran the actual Bionic open-rename-unlink test; each FUSE TTL mode also ran mmap (shared read/private COW), DAC and lock tests. The compiled probe is intentionally not promoted to MediaProvider or used as a general Android storage daemon.

### Native SilkFS regression matrix

Same synthetic matrix as Phase B, after the final namespace fixes; a sequential repeat without a parallel test build is reported. Bulk is the synthetic 32 MiB workload, not physical media bandwidth.

| Inline threshold | Cache mode | Small files/s (1024 files) | Live small files | Bulk MiB/s | Total live files |
|---:|---|---:|---:|---:|---:|
| 0 | HostMapped | 189.8 | 1024 | 403.4 | 1025 |
| 4096 | HostMapped | 5150.6 | 0 | 263.5 | 1 |
| 4096 | Software | 5180.9 | 0 | 427.1 | 1 |
| 0 | Software | 177.2 | 1024 | 1798.1 | 1025 |

### Final gates

All production changes were tested after the last runtime edit. The committed C probe sources were rebuilt and both Native/Browser Android cold-boot checks repeated after the formatting hook.

| Gate | Result |
|---|---|
| `dotnet test Fiberish.SilkFS.Tests/Fiberish.SilkFS.Tests.csproj -c Release` | 14 passed, 0 skipped, 0 failed |
| `dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release` | 2583 passed, 1 skipped, 0 failed (2584 total) |
| Same full suite, `-p:FiberAArch64Smp=true -p:FiberI386Smp=true` | 2646 passed, 1 skipped, 0 failed (2647 total) |
| Native CLI Release + Android persistent profile dry run | pass |
| Native and Browser libfuse defaults | 12/12 each |
| Native two-vCPU libfuse stress/concurrent | 2/2 |
| Native and Browser FUSE ABI fixture (poll, epoll, edge, oneshot, clone, MT, MT-clone) | 7/7 each |
| Native Alpine POSIX write/read + quota | 2/2 + 3/3 |
| Native Alpine storage stress, both tiers + crash/recovery and quota | 22/22 |
| Native synthetic SilkFS matrix | 4/4, repeated |
| Browser Release publish and frontend ESLint | pass |
| OPFS exclusive lease / durable offsets smoke | pass |
| Browser Alpine POSIX write/read, inbox duplicate rejection, plain/gzip TAR export, SQLite inline v4 | pass |
| Browser quota (initial/grow/shrink across workers) | 3/3 |
| Browser storage stress and cache pressure | 20/20 |
| Browser Android device UI (persistent settings roundtrip and legacy real SHM frames, stop/cancel/exit/import) | pass |
| Native and Browser real ReDroid diagnostic cold boots | 2/2 each |
| Updated vold patch apply dry run against copied pinned source | pass (AOSP rebuild not performed) |

The unit skip is the existing image-asset-dependent Native container restart test. The earlier dual-SMP run revealed the empty-list allocation in the already-existing close-on-exec path; after the fix, a separate timing-sensitive parallel clock/task test failed once during concurrent builds, then passed on repeat and in the final suite. Final pass counts above are from the last production tree. No statfs constants were modified.

**Remaining product boundary:** the stock prepared fixture does not contain a rebuilt vold with the new selection property, and these checks stop after real post-fs-data storage diagnostics (runtime-controlled stop after sync). A full Launcher/MediaProvider scoped-storage test with the rebuilt AOSP image, APK install/uninstall/upgrade, and Android system-level shutdown remains distinct from the verified storage gate. No permission bypass or unverified FUSE passthrough path was introduced.
