# Experimental portable persistent data volume

> Historical baseline: Phase B removed the separate portable volume format.
> Current Native and Browser data volumes use [unified SilkFS](silkfs-unification-phase-b.md).

This is a generic Alpine/Linux filesystem experiment, not Android storage
compatibility. It does not replace native SilkFS or change existing image
mount defaults.

## Launch and implementation

The worker invocation `StartPersistentStoredImageShell` accepts an array
`[sameOriginImageJsonUrl, volumeId, quotaBytes, rows, cols]`. The prepared
image must contain an existing `/data` mountpoint. The worker opens the
origin-private file `podish-data-volumes-v1/<volumeId>.volume` using a single
exclusive OPFS synchronous access handle. The managed runtime receives an
opaque token, not an OPFS filename. The volume is mounted through the generic
`ContainerFileSystemMount` factory. No guest syscall can open an arbitrary
OPFS path. Reloading the worker and selecting the same volume ID reuses the
volume; a different ID is independent. A second writer to the same volume
fails to acquire the OPFS handle rather than sharing it unsafely. The handle
is closed on teardown, including kernel startup failure before mount.

The underlying `PersistentIndexedSuperBlock` uses the established
`IndexedMemoryInode` dentry/namespace implementation and
`MappingBackedInode` guest page-cache and mmap implementation. It introduces
a portable on-disk format rather than attempting to place a native mapped
SilkFS repository or SQLite provider inside the browser. The interface
`IPersistentVolumeStorage` supplies bounded random byte I/O and flush.
Metadata is resident; regular-file payload pages fault from disk on demand
and clean file-cache pages are reclaimable. The OPFS adapter never materializes
the entire user volume in the Wasm heap.

## Checkpoint format (version 1)

Two fixed header locations (0 and 4096) contain the magic, generation,
metadata extent descriptor, metadata SHA-256, and header SHA-256.
The checkpoint describes the live inode table, inode UID/GID/mode/type/times,
link count, raw byte names/targets/xattrs, directory edges, and per-inode
logical page-index to physical block-index mappings. Hardlinks use the
same inode and page mappings. Empty logical pages have no physical block.

Page writeback allocates or reuses uncommitted 4 KiB blocks by copy-on-write.
The current committed generation's data and metadata are not overwritten.
A commit writes dirty linked file pages and a complete metadata checkpoint,
flushes, writes the new header, flushes, and durably retires the old header
before reclaiming its unreachable blocks. If publication becomes uncertain,
the current mount rejects further durable commits and must reopen for
recovery. A mount chooses a valid checksummed checkpoint and fails if the
nonempty volume has no valid checkpoint; it does not silently initialize
over damaged user data. An initial empty checkpoint is created immediately.
Open-unlinked inodes retain runtime pages until their final reference
disappears but do not appear in the durable namespace.

An explicit fsync/fdatasync (including directory fsync) commits the volume;
global sync commits once per volume after shared mapping writeback. Clean
shutdown checkpoints the volume. Unflushed work may be lost on worker kill.
Recovery tests model torn headers, not every possible filesystem/power-loss
fault. This is not a certified crash-consistency guarantee.

## Quota and current limits

Quota is a per-mount logical file-length limit in bytes (0 means no explicit
limit). It charges sparse logical length, counts hardlinks once and retains
open-unlinked bytes until final close. Write and truncate growth are checked;
a write crossing the boundary can return a short count, then ENOSPC.
Shrinking quota below used size prevents further growth without deleting
existing files. Quota is independent of guest memory and browser origin
storage. The physical volume has COW/metadata overhead, and origin space can
be exhausted before logical quota; OPFS quota failures propagate via guest
I/O/writeback errors. This prototype does not supply the separate statfs
capacity contract.

Scope limits to address before large production devices:

- The entire inode/dentry/page-index metadata set is resident. Each commit
  serializes all reachable metadata (bounded at 64 MiB in this prototype),
  computes checksums, and enumerates dirty pages; per-write quota accounting
  currently scans tracked inodes. This needs profiling and incremental
  metadata/usage accounting for large trees and fsync-heavy workloads.
- The allocator reuses blocks only after a safe commit. Physical backing
  length is a high-water mark, not compacted online; fragmentation, metadata
  growth, and transient COW overhead affect real origin quota.
- No concurrent native vCPU/multiwriter guarantee. Browser mount is single
  owner in one dedicated worker. Advanced Linux guarantees (e.g. all
  O_SYNC/O_DSYNC/RWF behaviours, platform fscrypt, ACL/SELinux enforcement,
  mmap+quota under concurrent writers, power-loss stress, and a complete
  POSIX differential suite) remain unqualified. Guest permissions remain
  implemented by the common VFS rather than OPFS.
- At the component stage this was not an export UI, Android APK importer,
  FUSE implementation, shared host directory, snapshot service, or cache.
  The integrated Linux prototype adds stopped-volume tar export/upload and
  an independent Browser image cache; see [integrated verification](storage-alpine-integration.md).
  Browser origin eviction and user clearing site data can still delete
  the backing file.

## Verification

`Fiberish.Tests/VFS/PersistentIndexedVolumeTests.cs` covers remount
with inode identity/hardlink, symlink, bytewise name rename, ownership/mode,
xattr, sparse random read/write, shrink/grow, open-unlinked quota lifecycle;
guest vector write quota; torn checkpoint recovery; failed initialization
and handle disposal; repeated commits reuse retired blocks; global sync
of metadata-only changes.

`tests/browser-storage/opfs_handle_smoke.py` runs a real headless Chromium
dedicated-worker smoke on a fresh origin/profile. It verifies offset I/O,
flush, exclusive writer lease, and reopening persisted bytes after abrupt
worker termination. This is OPFS adapter evidence, not a substitute for a
real Alpine/Wasm guest filesystem test.
