# Independent persistent storage prototype — Alpine validation

> Historical baseline: Phase B removed the separate portable volume format.
> Current Native and Browser data volumes use [unified SilkFS](silkfs-unification-phase-b.md).

Scope: initial Engine slice of the Android storage architecture, implemented
and validated with **Alpine 3.22.0 ARM64** only. No Android boot or APK
installation was performed. The original Android launch configuration and
the default Linux overlay backends are unchanged.

## Implementation and boundaries

```text
               Prepared indexed TAR image
                             │
       Native local TAR ─ layerfs ─ Browser verified OPFS image cache
                             │
                       read-only /
                  ┌──────────┼───────────┐
                  │          │           │
              /data        /run,/tmp   /mnt/share (Native opt-in)
        independent volume   tmpfs        hostfs
                  │
            Native: SilkFS OR persistentfs
            Browser: persistentfs on OPFS
```

The Native `--data-volume` host directory or Browser opaque volume ID is
separate from the image and session. A stopped volume can be reopened with a
different quota, and an exclusive lease prevents two writers. In the new
layout, pre-create actual directory mountpoints in the image; they are not
implicitly created in the immutable root.

- Native SilkFS remains the default data-volume format. It does not gain a
  new quota from this change. Native `persistentfs` and Browser use the
  same portable COW inode/metadata/page-checkpoint representation, built on
  existing IndexedMemory namespace and MappingBackedInode semantics, not a
  host directory pretending to support POSIX.
- Adjustable `persistentfs` quota counts logical file lengths (including
  sparse length), hardlinks once, and open-unlinked data until reference
  release. It does not preallocate physical storage. Over-quota shrink
  preserves existing files and prevents growth until space is released.
  This is an enforced write quota; it **does not implement real statfs**.
  The separate capacity-contract effort must be integrated before Android
  PackageManager admission. Native portable volumes are restricted to 1 vCPU.
- Browser immutable image cache is completely separate from mutable data.
  Fixed 1 MiB blocks are identified by verified served-TAR SHA-256 content,
  not OCI compressed-blob digests; there is bounded parallel predownload,
  demand caching, byte-budget eviction, range validation, and in-flight
  deduplication. `image-cache.json` remains a network-revalidated manifest;
  do not advertise offline readiness. The cache is not a backup.
- Tar backup traverses the stopped data superblock, not runtime mounts.
  A common portable PAX writer is used on both platforms (the .NET WASM
  target rejects System.Formats.Tar). Stream file contents, preserve numeric
  ownership/modes/times, hardlinks and symlinks, supported xattrs, and
  optionally wrap gzip. No automatic restore or snapshot. See limitations
  below.
- Browser user-selected file upload is streamed into separate temporary
  OPFS storage, then copied into the stopped Linux volume's fixed
  `/data/inbox`. It does not overwrite an existing entry or follow a
  symlink inbox; accepts a single filename, checks the configured quota,
  and has no arbitrary guest pathname or host directory mount API.
  This is an explicit **Linux diagnostic** workflow, not Android app-private
  file injection or a PackageInstaller replacement.

See [Native mount and volume tests](storage-volume-alpine.md) and
[portable filesystem format](browser-persistent-volume.md) for component
details, qualified by the integrated changes above.

## Reproduction

Prepare the official minirootfs archive and check the published SHA256. The
actual fixture used here is Alpine 3.22.0 ARM64:

```sh
# On a host with the pinned SDK and zig.
zig cc -target aarch64-linux-musl -static -O2 \
  tests/storage/alpine-posix-probe.c -o /tmp/alpine-posix-probe
python3 tests/storage/prepare-alpine.py alpine-minirootfs-3.22.0-aarch64.tar.gz \
  /tmp/alpine-storage.tar \
  --sha256 74eaa1f80aceb35a69f26a7772cd22848a51921323a32b2ae057b2a4c8188fd5 \
  --probe /tmp/alpine-posix-probe
# Run import from a disposable working directory, not the main repository.
podish import /tmp/alpine-storage.tar localhost/alpine-storage:3.22.0
```

Use the generated prepared OCI directory as IMAGE below.

### Native

```sh
podish run --rm --fs-backend layerfs \
  --data-volume /absolute/device-volume:/data \
  --data-volume-format persistentfs --data-quota-bytes 67108864 \
  --tmpfs /tmp --tmpfs /run IMAGE /bin/sh
# Exit, then run again with the same directory and a new quota if desired.
podish volume export /absolute/device-volume --output /absolute/backup.tar.gz
```

Optional `--volume /host/shared:/mnt/share[:ro]` is a separate native hostfs
mount. Existing SilkFS data volumes use `--data-volume-format silkfs`
(default), **without** a quota argument. Existing container defaults still
use overlays.

### Browser

Publish `Podish.Browser` using the preview SDK and wasm-tools workload
specified by the repo. For an AArch64-only prototype the tested flags are
`-p:FiberGuestI386=false -p:FibercpuBakingPreset=1.5m -p:WasmBlockJit=ON
-p:PublishReadyToRun=false`. The testing builds reused the unchanged CPU
library from baseline and compiled new managed storage/runtime code; do
not attribute any CPU-runtime changes to the prototype.

Place the prepared immutable OCI directory under published
`wwwroot/rootfs/`, and generate a verified range-cache sidecar:

```sh
python3 Podish.Browser/scripts/build_image_cache_manifest.py \
  /path/to/wwwroot/rootfs/image.json
python3 scripts/serve_browserwasm.py --dir /path/to/wwwroot
```

Visit the loopback URL with
`?dataVolume=alpine-demo&dataQuotaBytes=67108864&imageCache=preload&rawwasm=1`.
The data ID is origin-local; different IDs identify independent volumes.
The root is read-only and /data and /tmp,/run are mounted separately. Exit
the guest shell to allow upload and backup preparation; click the download
link to save the archive, then remove the temporary prepared backup if
desired. Reload to restart the same volume. The opt-in parameters do not
change Android's existing temporary-device UI. To use ordinary lazy image
caching rather than full predownload, omit `imageCache=preload`.

## Verification

All runs used independent scratch directories and a verified official
Alpine fixture, not Android. The AArch64 C guest probe performs sparse
reads, pread/pwrite, MAP_SHARED + msync, file and directory fsync, fcntl
locks, xattrs, EXDEV, truncate/extend, and use of a held fd after unlink.
The shell checks actual persistent hardlink identity, mode/UID/GID,
symlinks, read-only root, and isolated temporary files.

| Gate | Result |
|---|---|
| Native SilkFS and persistentfs two-process Alpine probes | PASS write/read, POSIX probe |
| Native hostfs sharing separate from /data | PASS actual guest-produced host file |
| Native logical quota 4096 → 8192 → 2048 bytes | PASS real ENOSPC, resize and data retention |
| Browser two fresh WASM workers | PASS shell and same C POSIX probe, same volume |
| Browser quota across three workers | PASS ENOSPC, grow, shrink without data deletion |
| Browser user-selected file upload + duplicate rejection | PASS actual persisted guest file |
| Browser gzip tar download | PASS archive contains expected guest files/permissions/link metadata, no tmpfs |
| Browser Linux console UI | PASS real Chrome shell exit, upload, backup/download, restart |
| Browser cold/warm predownload | PASS 10 cold TAR requests → 0 warm; sidecar request remains |
| Browser OPFS component smoke | PASS exclusive lease, worker termination after flush, reopen |
| Browser image-cache component | PASS corrupt block recovery, range correctness, quota, dedup, predownload, browser reopen |
| Focused Engine VFS/volume regression suite | 84 passed, 0 failures |
| Final tar/inode regressions after libarchive linkname fix | 19 passed, 0 failures |
| Native and Browser extracted with macOS BSD tar | PASS original file and hardlink have same host inode, symlink target/content retained |

Raw artifacts in the explicitly created implementation worktree parent
`/private/tmp/podish-storage-parallel.NabtsW/`: `verified-native-*`,
`verified-browser-*` and `integration-storage-regression.log`. These
paths contain only synthetic test state. Final verified Browser publish,
including the small prepared Alpine rootfs, is
`/private/tmp/podish-storage-parallel.NabtsW/browser-delivery/wwwroot`.
The final Native CLI is in this worktree at
`Podish.Cli/bin/Release/net12.0/Podish.Cli.dll`. The verified browser warm run
still requests image-cache.json once, but no image.json, indexes or TAR
payload from the server. This proves network traffic reduction for the
small Alpine image, not a measured Android boot-speed improvement.

## Remaining work

The prototype is functional but does not claim complete POSIX or Android
compatibility. In particular:

- Browser and Native portable volume need large-file/load tests, incremental
  metadata and quota accounting, crash/fault stress, full Linux ABI/POSIX
  differential coverage and physical capacity accounting; checkpoint
  rewrites are currently O(number of inodes and pages), metadata is resident,
  and allocation high-water marks do not compact online.
- Actual statfs/fstatfs capacity, guest inode quota, physical headroom, and
  quota errors due to host storage exhaustion remain separate work; do not
  fake capacity or alter Android's space check.
- Browser storage quota/eviction are origin-controlled; clearing site data
  can remove volumes. Complete installation/runtime asset offline support
  and persistent offline manifest pinning are not implemented. Current
  predownload is full image, not a trace-prioritized Android boot working set.
- User data tar backup preserves tested logical file content and metadata,
  not sparse-hole topology. Sockets and non-UTF8 path names/targets are
  explicitly rejected by exporter. No tar restore, VM snapshot or app-level
  backup; abandoned temporary Browser export/upload staging may need cleanup.
- Android init's full read-only-root mount layout, required /metadata state,
  native MediaProvider/vold FUSE integration, mount namespaces and scoped
  storage policy, SAF, and actual signed APK installation remain future gates.
  Linux upload inbox does not establish any Android permission or package
  policy. The stock Android fixture has not been changed.

Separate implementation worktrees/branches were used:
`impl/storage-volume-native` (9c813f19, d5367216),
`impl/storage-browser-posix` (f76a0dd1, 140c1d35, 0a723fbf, 5320f604,
95d818c8; also carries a cherry-picked Native dependency for testing),
`impl/storage-browser-image-cache` (a107c5a8, 63ec241d), and
`impl/storage-alpine-integration` (combined implementation and verification).
No main/Android game branch merge or push has been done.
