# Scheduler-aware file mappings: read path and writable shared mapping boundary

The generic async read path is introduced for regular-file backends that need
the guest scheduler to execute a file operation (e.g. a userspace filesystem
daemon). It also retains the existing streamed LayerFS fault path. It is not an
implementation of writable shared mappings for a guest-served filesystem.

## Read contract

* `MappingBackedInode.SupportsAsyncMappingRead` opts in to asynchronous reads;
  `RequiresAsyncMappingRead` prevents a cold read from silently going through
  the synchronous backing-page path. `ReadMappingPageAsync` takes the guest
  task, mapping file, managed destination and offset.
* `RequiresMmapIoFile` retains the original open-file description when creating
  the VMA's file holder (e.g. a daemon-specific handle in `PrivateData`). Closing
  the caller's descriptor does not release that handle prematurely; creating a
  mapping does not open an unrelated second daemon handle.
* `VMAManager.TryGetFilePageRead` plans a cold request by mapping identity,
  page index, offset, length and backend read epoch. `ReadFilePageDataAsync`
  retains the mapping across the asynchronous response; it does not retain a
  naked sparse page pointer across suspension. Installation rechecks the
  request, and private write faults still use the existing COW machinery.
* Mutable backends must call `InvalidateAsyncMappingReads` at a data mutation
  boundary and separately implement coherent installed-page invalidation;
  the epoch invalidates *in-flight* reads only. No cache-coherence semantics
  follow from opting in to async reads.
* A backend that has not implemented safe async dirty writeback can override
  `SupportsWritableSharedMmap` to false. The mmap and mprotect syscall paths
  reject writable shared mappings with EOPNOTSUPP rather than accepting a mapping
  and losing dirty data. Read-only shared and private COW mappings remain possible.

The unit regression exercises async completion, NO_WAIT, fd lifetime, an
unmap racing a suspended reply, read epoch changes, private COW and rejection of
writable shared mappings on a non-LayerFS fake backend:
`Fiberish.Tests/Syscalls/AsyncMappingReadTests.cs`.

## Writable MAP_SHARED: remaining implementation decisions

Adding an await in msync alone is insufficient. Present code assumes all
cached-page writeback can finish before releasing address-space scopes; it is
valid for existing synchronous storage backends, not a guest daemon which must
run on the same scheduler. No new async writeback hook is enabled yet.

| Area | Existing path / concrete blocker | Required design |
|---|---|---|
| CPU store and dirty-page capture | `VMAManager.CaptureDirtySharedFilePages` scans native engine dirty bits and calls mapping.MarkDirty / inode.SetPageDirty. `OwnerPageSlots` records a boolean Dirty; `CompleteCachedPageSync` clears it by page index. An async reply can race a new store, or a new resident page at the same index; a boolean cannot identify the submitted generation. | Under established address-space safepoint, capture immutable managed page data, file offset/EOF, backend generation, page identity and dirty generation. Ensure a store after snapshot is observable even if the native dirty flag was already set (rearm tracking or write-protect; do not assume another dirty scan distinguishes it). Clear dirty only for the same page/generation after successful complete write. |
| Explicit fsync / fdatasync | `SyscallHandlers.Filesystem.FsyncAsync` first calls `ProcessAddressSpaceSync.SyncMappedFile` (synchronous scope, all mapped address spaces), then inode.WritePages; only durable flush currently has an async method. The early sync already writes and swallows VMA-level failures. | Split capture under scoped pause from asynchronous submission after scope release, deduplicate overlapping inode/page work, retain appropriate file descriptions, return writeback errors (including short writes), and await daemon fsync only after successful page writes. Preserve synchronous behavior for existing backends. |
| Explicit msync | `SysMsync` validates range/flags then calls synchronous `SyncSharedRange`, whose `SyncVmArea` discards the SyncCachedPages return. It currently does not differentiate MS_SYNC from MS_ASYNC in writeback. | MS_SYNC awaits ordered writeback for the requested shared range (honor holes, invalidate and errors), MS_ASYNC schedules dirty work without blocking while still preserving data. The daemon must be runnable while the caller awaits. |
| VMA topology changes | `ProcessAddressSpaceSync.MunmapCore`, RemapFileRange, Mprotect, MadviseDontNeed sync before changing topology; `VMAManager` also calls SyncVmArea inside split/munmap/release paths. These happen inside scope and may destroy the last mapping file reference. | Separate capture and topology change from actual I/O; retain a daemon handle valid beyond fd close and final unmap. Linux munmap does not require a durable fsync, but dirty page data must remain available and writeback must continue without a VMA. MAP_FIXED replacement and process exit must follow the same contract. |
| Writeback in flight and reclaim | `AddressSpacePolicy.ReclaimFromCaches` skips dirty entries then calls TryEvictCleanPage; synchronous `SyncCachedPage` currently exposes a native pointer through a synchronous span. `MaybeRunMaintenance` invokes synchronous SyncAllMappedSharedFiles then reclaim; allocation-time reclaim cannot suspend. | Retain mapping/inode/file leases and dirty/in-flight ownership independently of a VMA. Never span await with an unmanaged page pointer or lock/safepoint lease. Reclaim only clean, non-in-flight pages; put a bounded scheduler-owned writeback queue outside allocation callbacks with cancellation and backpressure. Account for extra snapshot memory and retain enough memory for daemon progress. |
| Read/write/truncate coherence | Generic `ReadMappingPageAsync` rejects a stale cold response by epoch only. Existing mapped pages are shared with the page cache; `TruncateWithContextCore` / `NotifyInodeTruncated` / `Mapping.TruncateToSize` can unmap or discard pages and change EOF. | Serialize ordinary writes, mapped writeback, truncate, fallocate and invalidations as required by per-inode semantics; ensure stale async write cannot resurrect truncated bytes or overwrite newer writes. Preserve read-after-store across fd access and alias mappings, enforce EOF/SIGBUS, and decide supported daemon cache/invalidation protocol before enabling writable mapping. |
| Container-wide sync, unmount and teardown | `SyncContainerPageCache` iterates mapped address spaces, open file Sync and superblock inode.WritePages synchronously; best-effort errors. Release paths and mapping final close may run without a live guest task. | Scheduler-aware drain must execute while daemon can receive requests. Global sync needs async phase outside all address-space locks; closing daemon/unmount returns/records EIO or ENOTCONN for outstanding writes, not false success, and releases retired leases exactly once. Coordinate graceful exit and forced process/daemon termination independently. |

A future generic writeback abstraction should own a bounded queue of immutable
page snapshots (or weak plans which become snapshots immediately before
submission), maintain per-inode write ordering and page-generation state with
stable references, and support explicit durability barriers. Merely adding
`WritePageAsync` with a raw page pointer or a synchronous wrapper around a
guest-daemon RPC introduces deadlocks/data loss. FUSE protocol details such as
WRITE_CACHE, handle selection, daemon cache coherence and invalidation must
be defined in the backend before it opts in. Until then the explicit
writable-shared rejection is the supported boundary.

Validation for enabling the capability should include: two aliases and two
processes storing the same file; repeated writes during a suspended response;
short write/ENOSPC and failed fsync; close(fd) + munmap and unlinked file;
truncate during writeback, post-EOF fault, and hole extension; reclaim under
pressure while daemon requests are pending; process exit, daemon disconnect,
and clean unmount; explicit MS_SYNC/ASYNC and fsync/fdatasync with errors.
Check byte-for-byte content via direct read and after remount where applicable.

## Streamed LayerFS regression

Validated the same managed code in a real Chromium session using a fresh
AArch64 browser WASM publish, existing 1.5m AArch64 CPU library, and the
`tests/browser/cold_file_io.py` harness. This intentionally uses a tiny
synthetic ARM64 Linux ELF and delayed HTTP-backed layer files, not Android or
a local warm tar image. The server holds the slow payload until an independent
guest process has successfully read the fast file. Cases:

| Probe | Result |
|---|---|
| read syscall on cold layer file | PASS |
| private mmap, close fd before cold first touch | PASS |
| first touch is paired store (legacy harness label `pusha`, ARM64 STP/LDP), verify unaffected source bytes and private writes | PASS |
| kill faulting child before releasing slow HTTP request | PASS |

All 76 FsFdReviewRegressionTests also passed on Native. Reproduction:

```sh
dotnet test Fiberish.Tests -c Release --filter FullyQualifiedName~FsFdReviewRegressionTests
python3 tests/browser/cold_file_io.py /path/to/published/wwwroot --arch aarch64 --chromium /path/to/chromium
```

The Python harness retains its i386 default for existing builds and uses the
new current worker client API. In the trial run the raw logs are under
`/private/tmp/podish-storage-fuse-stress.fCb7D9/`:
`native-asyncmapping-tests-retry.log`, `async-mapping-publish.log` and
`async-mapping-browser-v3.log`. Browser logs emitted 404s for optional
resources during startup but the four cases reached guest exit 0, verified
payloads and sibling progress; no slow response was released early.
