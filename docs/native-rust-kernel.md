# Native Rust kernel

Native builds of Fiberish.Core and Fiberish.Tests select `FIBER_NATIVE_KERNEL`.
[The kernel crate](../Fiberish.Kernel/src/lib.rs) uses Rust std and rusqlite. [Fiberish.Netstack](../Fiberish.Netstack/Cargo.toml) links it into
the existing Native cdylib and staticlib so NativeAOT links one Rust runtime and
allocator. All kernel exports use the `fk_` prefix. Rebuild libfibercpu, the Rust artifact
and the managed assembly together. A pre-migration netstack binary lacks those
symbols. The Wasm32 archive links a limited subset of the same crate.
See [Browser AArch64 syscall dispatch](browser-rust-syscalls.md) for the
shared futex and FD tables, per-round borrows and direct SVC coverage.
The [file-read completion policy](../Fiberish.Kernel/src/page_read.rs)
also runs in both builds. Native validates the address-space generation.
Browser uses a per-VMA generation to avoid retrying unrelated reads.
The [shared host I/O queue](../Fiberish.Kernel/src/io_queue.rs) owns
admission, ordered dispatch and completions for
[Browser OPFS](browser-rust-syscalls.md#silkfs-外置文件异步读取),
[Native SilkFS](../Fiberish.Core/VFS/NativeSilkPayloadReader.cs) in Software mode
and [Native Hostfs](../Fiberish.Core/VFS/HostInode.NativeIo.cs). Each volume has 32 tickets, 16 active slots and a 64 KiB Rust buffer
budget including undelivered results. Earlier reads of an inode may overlap.
Any other operation on that inode waits for its predecessors, including a
dispatched write whose task has exited. Other inodes can pass that barrier.
A busy backend keeps the original ticket queued until the next wakeup.

Browser AArch64 lanes can [submit aligned reads](browser-rust-syscalls.md#worker-提交整页定位读)
through a per-volume port. Its four slots share both budgets with owner
requests. A lane allocates only an ID and a fixed record. The owner resolves
the original description before publishing fd changes. Only validated misses
enter dispatch order and acquire a buffer, using the same ID. A cache hit,
fault or abandoned slice releases unused credits at join or slice cleanup.
Native keeps admission counters inline with no lane port.

The [scheduler adapter](../Fiberish.Core/Core/HostIoQueue.cs) borrows Rust
buffers only during submission and polling. Each worker owns its bytes.
On Native, four dedicated background threads serve all volumes in the process.
A canceled read retains its physical slot until the worker reports completion.
The scheduler checks the ticket before copying data. SilkFS and the pager
check inode and mapping versions before publishing pages. The default Auto
and HostMapped modes keep their existing behavior. Use
`SILKFS_PAGE_CACHE_MODE=Software` to exercise this path.
The adapter accumulates Stopwatch ticks for queue delay, dispatch to backend
completion and completion to scheduler polling. Worker timestamps are optional.
Without one, service time includes wakeup latency.

The queue supports write, truncate, open, remove, flush and close requests.
[Delayed transport tests](../Fiberish.Tests/Core/HostIoQueueTests.cs) cover
their ordering and cancellation. The [Browser transport](../Podish.Browser/BrowserOpfsSilkPayloadStore.cs)
dispatches these requests to the OPFS payload worker. [SilkFS](../Fiberish.Core/VFS/SilkInode.Async.cs)
reserves the inode for a multi-step edit and releases the metadata session
before waiting. Writeback snapshots up to 16 consecutive pages per transfer.
It retries the unwritten suffix after a short write and checks for page changes
before clearing dirty state. The [Rust flush policy](../Fiberish.Kernel/src/silk_sync.rs)
allows one more pass for a racing writer. Persistent dirty pages cause EIO
and defer metadata publication until a later successful flush.

### Dedicated Native I/O workers

[NativeHostIoTransport](../Fiberish.Core/Core/NativeHostIoTransport.cs)
starts the four threads on demand. Its process-wide queue holds up to 64
waiting operations. If full, the transport leaves the ticket in the Rust
queue and wakes affected schedulers when a worker frees a slot. The .NET
adapter retains the original handle until physical completion. The worker
only posts a reply to the owning scheduler. It never writes a guest buffer
or calls into the Rust ticket table.

* SilkFS Software mode uses the same operations as [Browser OPFS](browser-rust-syscalls.md#silkfs-外置文件异步写回).
  Each Native worker opens the payload by inode number for one operation.
  Close orders earlier calls on the inode. Volume shutdown drains issued
  operations before the final synchronous writeback. Auto and HostMapped
  continue to use the mapped backend.
* On Hostfs, a scheduled vector read uses resident pages locally and
  requests cold bytes from the original open file. A short read returns
  its prefix. A mapped store or truncate can invalidate a pending reply.
  Cold bytes are transient so that a subsequent mapping still aliases
  the host file. For fsync and fdatasync the owner gathers mapped changes
  and runs page writeback before a worker flushes the mapped windows and
  the open handle. Unix retains the handle across unlink. Windows retains
  shared state and verifies file identity on the transient handle.
* Hostfs opens, writes, metadata and some file faults can still run on
  the scheduler. Synchronous metadata calls and lifecycle operations
  remain potential stalls. The worker count bounds concurrency, so four
  stalled host calls can delay new work on any volume.

[Transport tests](../Fiberish.Tests/Core/NativeHostIoTransportTests.cs)
exercise saturation, detached writes, cancellation and cross-file progress.
[Hostfs tests](../Fiberish.Tests/VFS/HostfsPageCacheWritebackTests.cs) hold a
flush open while reusing its fd for a different file, reading a short prefix
and flushing the second file. [SilkFS tests](../Fiberish.Tests/VFS/NativeSilkPayloadReaderTests.cs)
exercise promotion, resize, remount and worker errors.

### File mapping faults and range writeback

The [Rust mapping policy](../Fiberish.Kernel/src/mapped_io.rs) checks access,
page indices, EOF and the byte count for restartable file reads on both targets.
A writable shared mapping can use this path for direct SilkFS software-cache
files. Overlay copy-up and parallel vCPU fault handling keep their own constraints.
For private or read-only shared Unix Hostfs mappings with host window support,
a worker reads through the retained handle. After revalidation the scheduler
binds a live host window to preserve aliases. Window creation and stat still
run on the owner. Windows, non-restartable faults and shared writable Hostfs
faults keep synchronous handling.

For `MS_SYNC`, [the MM owner](../Fiberish.Core/Memory/VMAManager.MappedIo.cs)
collects dirty bits and retains the original file for each shared fragment.
It releases the engine snapshot and MM gate before awaiting storage.
A locked invalidate fails before any transfer. A hole reports ENOMEM after
valid fragments complete, with storage errors taking precedence. Requests
without `MS_SYNC` validate the range without forcing a durability barrier.
Retirement drops outstanding mapping references. Late replies cannot start
another fragment. A Hostfs flush can still cover an entire host window or fd,
even when only the selected guest pages have their dirty flags cleared.

SilkFS snapshots the page slot, dirty generation and submitted bytes. Write
completion checks all three before clearing dirty state. Dirty pages outside
the requested range stay pending and defer inode-wide metadata publication.
The [SilkFS range tests](../Fiberish.Tests/VFS/SilkAsyncMutationTests.cs)
also cover identical-byte rewrites and a synchronous unmap during a queued write.

The [LayerFS index](../Fiberish.Kernel/src/layer_index.rs) assigns stable
slots to normalized paths and indexes raw child names in insertion order.
The managed adapter retains entry objects and lazily creates inodes by slot.
Browser uses the [Rust window cache](../Fiberish.Kernel/src/layer_cache.rs)
for immutable OCI ranges. See [LayerFS reads](browser-rust-syscalls.md#layerfs-镜像读取)
for stream ownership, cancellation and the Chrome regressions.

[OverlayFS](browser-rust-syscalls.md#overlayfs-复制与重命名) uses the same Rust
[copy-up](../Fiberish.Kernel/src/overlay_copy.rs), [whiteout](../Fiberish.Kernel/src/overlay_whiteouts.rs)
and [rename](../Fiberish.Kernel/src/overlay_rename.rs) modules on both targets.
The managed adapter keeps dentries and inodes alive. It serializes synchronous
namespace edits per overlay and calls the backing drivers. A suspended copy
holds private chunks in Rust and leaves the original lower file visible.
The last check before publication uses the current parent, including when
an ancestor moved while the copy was pending.

[SilkFS](browser-rust-syscalls.md#silkfs-元数据和持久化) shares the
[mount plan and name index](../Fiberish.Kernel/src/silk_metadata.rs),
[logical quota and storage choice](../Fiberish.Kernel/src/silk_payload.rs)
and [flush state](../Fiberish.Kernel/src/silk_sync.rs). The adapter commits
directory edits and link counts in SQLite before dropping namespace references.
Zero-link rows survive until payload deletion so a mount can finish cleanup
after a forced stop. The per-volume session gate protects submission. Queued
writeback releases it before waiting for the storage worker. The persistent schema and file layout are unchanged.

The [Rust metadata store](../Fiberish.Kernel/src/silk_db/store.rs) uses
rusqlite with cached statements. Native links bundled SQLite into
`fiberish_netstack`. Each [Native session](../Fiberish.Kernel/src/silk_db/executor.rs)
opens the connection on its own thread. Calls and queued edits share a FIFO
with 32 waiting slots. Close disconnects the sender and joins the owner after
it finishes accepted work and callbacks. The [managed bridge](../Fiberish.SilkFS/NativeSilkSession.cs)
holds the session and ticket in separate SafeHandles. The callback only posts
a scheduler wake. Callers may poll the final result after closing the session.

Browser links SQLite and its OPFS VFS into a [separate Wasm worker](browser-rust-syscalls.md#silkfs-和-rusqlite).
On both targets a dirty inode flush and the final row deletion following a
queued payload removal can park their caller. Retirement cancels an unclaimed
batch or detaches the waiter from a running one. An abandoned flush restores
the inode dirty flag. Synchronous queries, directory transactions, inline
payload transitions and shutdown can still wait behind earlier requests.

A single [request](../Fiberish.Kernel/src/silk_db/wire.rs) carries
a lookup or an ordered batch of edits. Rust validates the entire batch
before starting a transaction. A failed edit rolls back the batch.
A returned buffer belongs to the caller until release and holds no borrowed
SQLite memory. The request format is internal to the build. Rebuild both
sides together when changing it.

Both targets now use the [same path walker and mount state](browser-rust-syscalls.md#共享路径解析与挂载).
For `fk_inode_mapping` both pass a 64-bit address-space ID, including on
wasm32. Rebuild the managed and Rust libraries together when switching from
the previous VMA index pointer signature.

See the [migration plan](native-rust-roadmap.md) for the scope and verification criteria.

## Ownership

| Rust module | Native state and operations | C# responsibilities |
| --- | --- | --- |
| [registry](../Fiberish.Kernel/src/registry.rs) | PID/TID allocation, membership, recycled slots and checkpoint high water mark | Root array, scheduler admission, process tree and reaping |
| [task](../Fiberish.Kernel/src/task.rs) | Process, thread identity and status, credential tuples, ID transitions, limits, generation-checked wake arbitration and AArch64 identity reads | Group lists, capability and Android policy, exec and clone orchestration, continuations |
| [scheduler](../Fiberish.Kernel/src/scheduler.rs) | Runnable FIFO, slot recycling, cohort removal, priority donation, aging, ordering and affinity assignment | Task roots, scheduler thread, CPU execution and joins |
| [resident](../Fiberish.Kernel/src/resident.rs) | Persistent worker loop, submit, wait, shutdown and bounded local dispatch | OS thread creation, guest execution callback, owner rendezvous and fallback |
| [leases](../Fiberish.Kernel/src/leases.rs) | Generation checks, priority, CPU affinity and single claims for extra ordinary tasks | Eligibility checks, stable roots, token retirement and completion |
| [lanes](../Fiberish.Kernel/src/lanes.rs) | Concurrent per-vCPU queues, local selection and affinity-aware stealing for approved futex wakes | Round admission, task roots, running a replacement slice and settling async waits |
| [timer](../Fiberish.Kernel/src/timer.rs) | Hierarchical wheel, expiration, cancellation and deadline queries | Clock, callback lifetime and execution |
| [signal](../Fiberish.Kernel/src/signal.rs), [exit](../Fiberish.Kernel/src/exit.rs) | Dispositions, pending queues, masks, recipient and signalfd selection, restart rules, task and thread group epochs | Capture process group membership on ingress, validate identities at delivery, build guest frames, coordinate ptrace and wake or retire tasks |
| [vcpu](../Fiberish.Kernel/src/vcpu.rs) | Direct AArch64 SVC dispatch, identity results and private futex operations | Slice admission, handle lifetimes, scheduler handoff and fallback |
| [futex](../Fiberish.Kernel/src/futex.rs) | Private/shared keyed buckets, tickets, same-slice park and resume, masked wake, two-key operations and completion FIFOs | Guest memory access, PI owner coordination, timers, delivery of wake callbacks |
| [vma](../Fiberish.Kernel/src/vma.rs) and [edit plans](../Fiberish.Kernel/src/vma/) | Ordered regions, labels, gap search, mapping generation, split/merge, permission and advice transactions, fork, growth, fault and COW decisions, pin plans, sparse page transfers, writeback windows | Host attachments, engine rendezvous, page acquisition, copying bytes, PTE and JIT effects |
| [mm_syscall](../Fiberish.Kernel/src/mm_syscall.rs), [mapped_io](../Fiberish.Kernel/src/mapped_io.rs) | Mapping arguments, heap and remap actions, lock limits, advice, file reads and sync windows | ABI decoding, resource queries and executing requested effects |
| [mm_object](../Fiberish.Kernel/src/mm_object.rs), [owner_pages](../Fiberish.Kernel/src/owner_pages.rs), [page_index](../Fiberish.Kernel/src/page_index.rs) | Anonymous object lineage, attachment slots, resident transfer, backing visibility, sparse and dense PTE directories | Payload roots, per-owner gates and mapping effects |
| [rmap](../Fiberish.Kernel/src/rmap.rs), [window_cache](../Fiberish.Kernel/src/window_cache.rs) | Reverse-map aliases, host window identity, page leases, lock runs and retirement | Root arrays, mapped handles and OS lock calls |
| [shmem](../Fiberish.Kernel/src/shmem.rs) | Shared tmpfs and memfd file length, growth reservations, sparse transfers, mount accounting and seals | Inode gate, mapping page acquisition, timestamps, memfd display name and writable mapping census |
| [sysv_shm](../Fiberish.Kernel/src/sysv_shm.rs) | Shared memory identifiers, attach and removal decisions | Referenced files and address-space effects |
| [pages](../Fiberish.Kernel/src/pages.rs), [page_cache](../Fiberish.Kernel/src/page_cache.rs), [pressure](../Fiberish.Kernel/src/pressure.rs) | Backing segments and runs, slot generations, page references, inode page directory, writeback plans, quota and reclaim | Host memory, file mappings, physical page handoff, driver I/O and OS locking |
| [coherence](../Fiberish.Kernel/src/coherence.rs) | Deferred remaps, invalidation batches, write protection, engine membership and observation sequences | Engine references, cache reset and TLB actions |
| [mount](../Fiberish.Kernel/src/mount.rs), [superblock](../Fiberish.Kernel/src/superblock.rs) | Namespace lookup, mount lifetime and flags, transaction order, superblock lifetime and inode membership | Namespace gate, driver roots and release callbacks |
| [dcache](../Fiberish.Kernel/src/dcache.rs), [inode](../Fiberish.Kernel/src/inode.rs) | Byte keys, IDs, hash state, LRU, aliases, binding reservations, rename and mount exclusion, typed references, writable opens, mapped address spaces and eviction decisions | Driver inode numbers, directory gates, object roots, notifications and tracing |
| [directory](../Fiberish.Kernel/src/directory.rs) | Directory record layout, creation reservations and exchange steps | Guest buffers, cancellation hooks and filesystem operations |
| [path_bytes](../Fiberish.Kernel/src/path_bytes.rs), [path](../Fiberish.Kernel/src/path.rs), [namei](../Fiberish.Kernel/src/namei.rs), [dac](../Fiberish.Kernel/src/dac.rs) | Component walk, link expansion, mount traversal, dirfd, creation, link, rename, unlink, timestamps, file allocation and permission checks | Driver lookup, mutation, credentials and delivery of walk results |
| [fd](../Fiberish.Kernel/src/fd.rs), [file](../Fiberish.Kernel/src/file.rs), [io_commit](../Fiberish.Kernel/src/io_commit.rs), [notifier](../Fiberish.Kernel/src/notifier.rs) | Task to table membership, descriptor allocation and replacement, CLOEXEC, fork, range close, file references, flags, seek, position arbitration, transfer lengths, leases and last-close notification barriers | Binder identity, async I/O, final driver close and signal delivery |
| [restore_mm](../Fiberish.Kernel/src/restore_mm.rs), [restore_vfs](../Fiberish.Kernel/src/restore_vfs.rs) | Capture IDs, anonymous roots, private page deduplication, snapshot budgets, reconstruction order, page and open description identities | Serialization, rebuilding driver objects and replaying page data |
| [file_lock](../Fiberish.Kernel/src/file_lock.rs) | POSIX and OFD range conflicts, split/merge, flock and cross-inode wait graph | Owner references and wake callbacks |
| [pipe](../Fiberish.Kernel/src/pipe.rs) | Ring storage, FIFO endpoint generations, capacity, per-user page charges, async subscribers, packets, splice reservations and readiness | Buffer transfers, reader roots and wait delivery |
| [epoll](../Fiberish.Kernel/src/epoll.rs) | Interest masks, nested epoll graph, edges, one-shot state and ready queue rotation | Driver polling, listener subscriptions and wait dispatch |
| [event](../Fiberish.Kernel/src/event.rs) | Native eventfd counters and shared Native and Browser timerfd generations, deadlines, expiration counts and readiness | Round timespec values up to wheel milliseconds, register callbacks, restore absolute deadlines and notify waiters |

The C++ CPU/JIT and C# devices, host drivers, Binder implementation,
remaining filesystem providers, Linux syscall decoding and global scheduler
admission retain their roles.
The Native public collection types for pending signals, signal actions,
resource limits and Dentry.Children changed. NativeDentryChildren keeps the
FsNameMap operations and returns a snapshot for enumeration. Host code
should use the snapshot/restore methods,
action lookup, and TryGetResourceLimit/TrySetResourceLimit. Checkpoints carry
logical values and identities, never an FFI address or an allocator index.

## Concurrency and lifetime

- SafeHandle owns each opaque allocation. Rust borrows it for a synchronous
  call. An Arc keeps a process alive through its tasks and range endpoints
  alive through both VMA views. Callback tokens and file slots resolve to
  managed objects on the C# side. A slot must never escape its table operation.
- The scheduler is the only writer of PID/TID membership. Each registry and
  each FD table serializes lookup with publication of its managed root array.
  This replaces the old immutable lookup snapshots. A parallel I/O operation
  pins its file under the table gate and releases the gate before I/O.
- Native AArch64 workers can enter Rust directly for identity reads,
  private untimed futex registration and wake selection. A worker can resume
  a peer that still owns its lane or claim an eligible waiter from a previous
  round. The owner handles async registrations, PI and mapping mutations.
- VM edits use the existing owner protocol. An atomic boundary alone cannot
  make a multi-step mapping change safe during arbitrary Guest execution.
  Keep the Rust range order and managed file roots aligned at every insertion,
  replacement and removal. The host gates also serialize calls taking exclusive
  Rust borrows of an FD table, file lock domain, pipe or registry.
- The address space holds its registered engines and each engine records its
  current address space. Native CPU pointers may be reused across runtimes.
  An exec staging engine therefore uses its own mapping for dirty-page
  capture until registered. Teardown removes membership before MMU release.
- Native allocations can outlive their last use until SafeHandle finalization.
  Monitor process RSS alongside managed allocation and pause data. The extra
  FFI calls and serialized lookups may affect throughput. Functional tests do
  not establish a performance or GC improvement.

## Native ready queue

Native and Browser use the same [Rust queue](../Fiberish.Kernel/src/scheduler.rs).
Each scheduler owns a FIFO and a pool of reusable slot numbers.
[NativeReadyQueue](../Fiberish.Core/Core/KernelScheduler.Native.cs) holds one
managed root per live slot. An old dequeue token can outlive TID reuse, so
lookup always uses the slot and task reference. A waiting task can retain
its token. The next wake marks it ready without duplicating the entry.
Every token holds the task's atomic slot cell until removal or queue teardown.
Rust checks both slot and admission generation before ordering a snapshot,
so slot reuse invalidates stale input. After dequeue the owner claims a task
with an atomic Ready-to-Running transition. Late wakes cannot revive zombie
or terminated tasks.

Before the first run, concurrent admissions and owner binding share a
scheduler-local lock. Once bound, only the owner changes the queue.
External producers post events, and a worker resuming its peer within the
current slice never places a second token on the queue. The owner lends
a reusable buffer to Rust for ordering and CPU assignment. Mixed and i386
cohorts remove selected positions in one pass, preserving skipped entries.
Checkpoint restore discards provisional slots and rebuilds the saved order.
The owner grants a bounded set of runnable tasks. On Browser, Rust can
assign a fresh job to a free lane while its peers are still running.
Managed queue reconciliation waits for the outstanding jobs to drain.

## Direct vCPU entry

The native AArch64 SMP scheduler admits an ordinary, untraced running task
at the start of a cooperative slice. It checks the installed interrupt
handler, pending syscall, retirement state and unmasked signals. Mixed-ISA
rounds, single stepping, syscall observers and any seccomp filter use the
existing dispatcher. External signals enter through the scheduler's urgent
queue. The owner applies them after the join.

The P/Invoke to `AArch64_RunKernelSlice` keeps the Rust task and futex table
alive through SafeHandle marshalling. The [CPU](../libfibercpu/src/aarch64_engine.cpp)
calls the native function pointer from `fk_vcpu_entry_v1` at SVC, passing
x0–x8, the advanced PC and a no-fault MMU read function. The CPU stores
none of these borrowed pointers in a persistent engine or clone. Rust
handles Linux AArch64 numbers 172–178 and eligible operations on number 98.
The [ABI](../libfibercpu/src/kernel_dispatch.h) has four outcomes.

| Outcome | CPU action |
| --- | --- |
| Return | Write x0 and continue under the usual budget and stop checks |
| Park | Preserve all arguments for restart, yield, and adopt the ticket on return to the lane |
| Wake | Write the total claimed count to x0 and yield for outstanding owner callbacks |
| Fallback | Pass the original SVC to the managed handler, keeping the rest of this slice on that path |

The last direct PC and per-engine counts are copied back once per slice.
A subsequent managed syscall takes precedence for restart bookkeeping.
For an admitted private `WAIT` or `WAIT_BITSET`, the owner passes the
published ticket to [wait completion](../Fiberish.Core/Syscalls/SyscallManager.ParallelFutex.cs)
without replaying the interrupt, comparing the word again or enqueuing
another waiter. A wake already delivered in the same round returns zero.
A pending wait keeps its original mask and uses the ordinary asynchronous
syscall bookkeeping for tracing and signal restart. Native and Browser
share this completion path and the Rust ticket allocator and buckets.

## Cooperative stops and address-space invalidation

The [round stop word](../libfibercpu/src/guest_round_stop.h) is shared by
the participating lanes. A worker can request service (bit 0). The
[scheduler](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs) publishes
urgent work before setting bit 1 and checks the queue again when starting
a round. [AArch64](../libfibercpu/src/aarch64_engine.cpp) polls at execution
checkpoints. Browser workers also watch the host interrupt sequence.
Service stops allow limited exceptions, including a local futex waiter
parking again. Neither bit acknowledges that a particular CPU has stopped.
The owner drains outstanding jobs before changing shared mappings.

* **TLB.** Each MMU core keeps a [1,024-entry invalidation ring](../libfibercpu/src/mem/mmu.h).
  [AArch64 engines](../libfibercpu/src/mem/arm_mmu.cpp) consume page tags
  from their own cursor and flush the TLB on overflow or identity change.
  The ring relies on serialized publication. Reader guards protect backing
  lifetime. Code-cache acknowledgments track a separate sequence.
* **Exclusive access.** An [i386 LOCK](../libfibercpu/src/i386/ops/ops_locked.cpp)
  without a safe atomic target leaves EIP at the instruction for owner
  replay after the join. A [Browser wide atomic](../libfibercpu/src/aarch64/memory.h)
  can request page promotion. The owner publishes that change after
  outstanding unguarded accesses have retired.
* **Tracing.** [ptrace](../Fiberish.Core/Syscalls/SyscallHandlers.Ptrace.cs)
  stops a task by identity. System call tracing stops at entry and exit.
  Single stepping reports a trap on completion of the instruction.
  Stopping one tracee does not establish that its address space is idle.

## Futex queues and the SMP join

The queue discipline follows [Asterinas futex.rs](https://github.com/asterinas/asterinas/blob/main/kernel/core/src/process/posix_thread/futex.rs).
Each kernel uses 64 buckets aligned to 64 bytes to bound idle memory across
containers. A randomized hash selects a bucket by address space and Guest
address or by backing inode and file offset. Bitsets filter the FIFO within
that identity. Intrusive links allow cancellation by ticket after a requeue.
Two-key operations lock buckets in ascending index order. When both keys
hash to the same bucket, one lock suffices. An undersized output buffer
causes a retry before any mutation.
The scheduler publishes every moved key and adjusts queue references before
running the first callback, even for batches larger than 64 tickets.

Asterinas disables page faults during the locked comparison. Here the native
AArch64 CPU already provides aligned atomic loads on stable mappings. A lane
snapshots the bucket epoch, reads the word with the no-fault helper, and
validates the epoch under the write lock before enqueue. Every wake advances
the epoch, including an empty wake. A failed probe or changed epoch leaves
the original syscall available for a fresh comparison by the managed worker
or owner. No guest memory access or managed callback runs under a Rust lock.

Only private WAIT, WAIT_BITSET, WAKE and WAKE_BITSET enter this path, with
no timeout, tracing, pending unmasked signal or seccomp filter.

During direct WAIT, Rust atomically changes the running task to waiting
and links the ticket to a reference-counted task status cell under the
bucket lock. The caller releases the lock and polls for at most 64 spin
hints while retaining its vCPU. A matching wake unlinks the ticket and
changes the task back to running. Both lanes can continue within their
original budgets without allocating a managed waiter or waiting for a join.
This bounded polling consumes host CPU and may miss a descheduled peer.

If the wait persists, the lane reacquires the bucket lock. A missing
ticket means the wake won. Otherwise the lane detaches the status cell,
restores the running state for syscall dispatch and transfers the same
ticket to the owner path. Only tickets on that path count toward the
managed key reference. One wake can select both kinds of tickets in FIFO
order. Its guest result includes both, while only the owner completions
enter the callback FIFO. After the join the scheduler publishes waiter
roots, delivers claimed tickets and arms any remaining waits through the
ordinary async syscall path. Checkpoints see only settled queue ordinals.

Timed and shared waits, mixed-ISA execution, PI, requeue, and WAKE_OP retain
owner dispatch. Guest CPUs are quiescent across CMP_REQUEUE comparisons or
WAKE_OP word updates and the Rust queue transaction. PI priority donation
and owner transfer retain their existing semantics. WAIT_REQUEUE_PI and
CMP_REQUEUE_PI still use the existing simplified requeue behavior.

## Native VFS and memory boundaries

The mount namespace gate protects both the Rust index and the managed
mount roots. Rust assigns unique IDs to distinguish dentry objects
with identical names. The child cache uses a separate gate per directory,
borrows the name bytes for lookup and copies them on insertion. Hash
collisions compare the original bytes, including non-UTF-8 names. The
index is allocated on first insertion. Enumeration copies roots under the
gate, then releases it before consumers can call the filesystem driver.
Mount pinning, child replacement, removal and pruning share the superblock
gate. The lock order is superblock, directory index, Rust object state.
A rename reserves its resolved source and existing target before invoking
a driver. Pinning a reserved dentry fails, and a pinned dentry rejects a
reservation. No mutex is held across the driver call or a FUSE await.
For a missing destination the parent and leaf name identify the reservation.
Recheck directory state after a blocking driver call.

The path controller copies byte paths, requests driver effects one at a
time and consumes the results before advancing. Native `openat2` enforces
`NO_XDEV`, `NO_MAGICLINKS` and `NO_SYMLINKS` during both normal lookup
and parent lookup for creation. `BENEATH`, `IN_ROOT` and `CACHED` return
`EOPNOTSUPP` until their semantics are implemented. Unknown bits return
`EINVAL`. A concrete filesystem retains its own inode numbers and content.

A superblock can start a new reference epoch after the previous mount
has released it. Binding a positive dentry stages its transition before
the adapter updates alias roots. Failed operations cancel the reservation.
The final unlinked inode release selects one finalizer. Exec admission
checks writable opens for `ETXTBSY`. It does not hold the executable
against new writable opens throughout the life of a running image. The close barrier
joins the open description and all dependent mappings before emitting the
close notification.

The ordered VMA index and managed handles share Rust ranges. Rust prepares
detached fragments and validates the whole affected window, backing page
indices, offsets and capacity. The adapter retains driver objects and
reserves root storage before publication. A stale edit cannot publish over
a newer generation. A single successful edit advances the mapping
generation once. Engine exclusion is still required across the host effects.
An edit does not roll back an external write already issued to a driver.
The internal mapping label and the user anonymous name are independent.
Rust validates the entire window for naming and wipe-on-fork, preserves
labels through split, remap and fork, and uses the internal label for heap
growth. Naming an unchanged window needs no additional map slots.

Fault planning separates access checks from the choice of zero, shared,
private or copied backing. An unpublished zero page has a reservation
ticket and generation. Changing permissions and restoring them still
invalidates the ticket. Remap preflights the union of resident private
pages and installed translations, including private pages without a PTE.
A fallback translation holds its old host page generation until the new
binding takes over. Dirty file windows use an exclusive virtual end and
an inclusive last backing page. Code-cache and write-protection sequences
are independent of the mapping generation.

### Backing page retirement during SMP execution

The scheduler holds a reader guard for each participating memory context
through execution and completion. [Rust](../Fiberish.Kernel/src/mm_lifetime.rs)
records the reader epoch and the required invalidation sequence for each
retired backing handle. A page can return to the pool after all older
readers have left and registered engines have acknowledged the required
address-space invalidation. A newer reader does not prolong an older
retirement.

[Address-space operations](../Fiberish.Core/Memory/ProcessAddressSpaceSync.cs)
hold a short guard across shared mapping synchronization, the mapping
edit and publication of any code-cache reset. This covers unmap, fixed
replacement, file remap, protection changes and `MADV_DONTNEED`. Publication
updates pending retirements for that address space before the guard
leaves. An edit that publishes no reset creates no future acknowledgment
requirement.

[The managed adapter](../Fiberish.Core/Memory/MemoryLifetime.cs) retains the
backing handles and releases them outside the Rust lock. A short output
buffer returns the required capacity without consuming any tokens.
Teardown rejects live readers before destroying the page pools. These
guards cover page backing. Engine and JIT code lifetimes still use their
own synchronization.

### File and mapping lifetime

* Path traversal preserves the byte spelling of each component. The directory
  ABI returns one driver action at a time and owns dirent packing, name
  reservation tokens and the rollback order for an exchange. Creation also
  reserves a missing leaf by parent identity and byte name. Cancellation on
  task retirement and normal completion can both attempt release.
* Task registration, clone, unshare and retirement update a Rust membership
  index and the managed root slots under the same gate. A snapshot checks
  the active table identity and the number of task references. The table
  gate serializes reference operations with descriptor mutation.
* Both targets pin the open description under the table gate before reading
  the guest vector or resolving data pages. A checkpointable scalar read
  gives its wait a separate pin so a failed park continues on the original
  description. Restore transfers a validated pin to the new wait. Reusing
  the numerical FD cannot redirect a completion.
* The shared Rust position token covers a synchronous commit. A suspended
  reader resolves guest memory again before publication. A new offset or
  append EOF after a partial transfer ends the contiguous prefix. Positioned
  calls leave the shared offset unchanged. Browser AArch64 workers borrow
  the same open description for [direct memfd reads](browser-rust-syscalls.md#共享文件偏移和向量读写).
* A pipe reservation keeps a pending splice from exposing its source to
  another reader. Cancellation makes the bytes available again. Each ring holds its
  charge against a per-scheduler user budget. Resize rolls back a failed
  reservation and final close releases the charge once.
* Namespace ownership, the implicit lifetime of an unpublished mount, and
  temporary file pins have separate transitions. A detached mount remains
  usable through its last open description and mapping. Named FIFO aliases
  share a publication gate. A short-lived peer advances a generation even
  when it closes before the other endpoint resumes.
* A mapping retains its own inode reference and the required driver
  resources. Hostfs can duplicate the original handle on Unix after the
  file has lost its name. A remap can temporarily give two VMAs the same
  mapping description. Only its final close retires that notification hold.
  On forced container shutdown, pending operations and process address
  spaces are retired before closing the namespace.
* Capture assigns IDs to anonymous roots, detects zero pages and shares
  one ID among aliases of each private page. Failed copies can cancel their
  new reservation. Only logical IDs and bytes go into the image.
* Restore validates description IDs, file-table slots, shared-futex inode
  groups, detached-file budgets, pipe endpoints and epoll dependencies.
  The adapter recreates concrete driver objects and supplies the native
  tables with newly resolved identities.

### Shared tmpfs and memfd

Native and Browser use [generated imports](../Fiberish.Core/Native/ShmemImports.g.cs)
for the same Rust state. Each inode retains the mount budget. The existing
`size=` contract charges logical file growth, including sparse gaps. The runtime
memory quota separately limits resident pages. A buffered write reserves its
growth before the first page acquisition. Completion publishes the copied
prefix and refunds any unused growth, including a gap if no bytes were
written. Final deletion returns the remaining charge even on a sealed inode.

The [adapter](../Fiberish.Core/VFS/IndexedMemoryFs.cs) acquires pages from the
same mapping used by faults and checkpoint capture. The Rust page index
identifies installed records and the address space tracks their dirty state.
A hole reads as zero. Sync of a resident shmem page requires no second write
through the file descriptor. This matters for an existing writable mapping
after `F_SEAL_FUTURE_WRITE`. Host-mapped vector writes on unlimited mounts
use the Rust write checks and publish the resulting size after copying.
The inode gate serializes EOF selection and publication across independent
append descriptions. Browser resolves a guest page before taking the gate
and can return a short count after a later fault.

File lengths are limited to `(2^32 - 1) * 4096` bytes because mapping
operations take an exclusive 32-bit page end. Larger writes and truncates
return `EFBIG` before a page index can wrap. See the
[Browser guest checks](browser-rust-syscalls.md#tmpfs-与-memfd).

### Page publication and host effects

* Each address space owns its heap bounds, region index, hot lookup hint,
  layout and mapping generation. Shared address spaces see the same heap
  changes. A private clone has independent heap state. File reads retain
  a reservation that must still match the object, index and range when
  I/O completes. A stale completion cannot replace a later page.
* The owner-page directory and its managed roots share a per-owner gate.
  Transfers lock the two owners in stable order and validate both slots.
  Allocation for COW runs outside these gates, followed by a fresh probe.
  A failed allocation or occupied destination keeps the source resident.
  Reverse-map callbacks receive a snapshot of the original roots even
  when a callback reuses a slot.
* Strict anonymous allocation checks quota and charges the pool in the
  same critical section. Rust selects already published speculative zero
  pages for discard before requesting reclaim. A bounded pass cannot
  chase pages concurrently published by other workers. The host releases
  the pool gate before any reservation callback or reclaim operation.
* Sparse backing lookups give private pages precedence over shared cache
  pages. File invalidation computes the complement of resident COW pages
  within the affected file window. Truncation distinguishes an exposed
  partial file tail from one shadowed by a private copy. Native host
  windows track page leases and locked runs until the last release.
* The engine registry selects live consumers and the minimum observed
  invalidation sequence. Rust orders the invalidation work. C# retains
  engine objects and invokes the C++ MMU and JIT at the rendezvous.

## Resident worker lifetime

The [shared pool](../Fiberish.Kernel/src/resident/pool.rs) owns admission,
job state and stop ordering. Native runs named Rust threads. Browser starts
Emscripten pthreads from Rust and returns to the JS event loop to receive
JIT modules. A resume must match the pool, lane and suspended step. A failed
lane closes admission and wakes waiting siblings. Shutdown joins the peers
before releasing their state.

The scheduler selects primary tasks. Since batch 25 every lane in an SMP
pool runs on a dedicated thread. Single-vCPU execution stays inline. The [Native adapter](../Fiberish.Kernel/src/resident/cpu.rs)
and [Browser adapter](../Fiberish.Kernel/src/resident/browser.rs) drive the
[CPU slice ABI](../libfibercpu/src/cpu_slice.h) outside the pool lock.
Native retains event callbacks for supported faults and interrupts.
Browser defers managed services to the owner. Each job has a
pool, lane and submission generation. Rust consumes a completed ticket
before resubmitting that lane. It records cumulative work and elapsed time
per target, including multiple jobs on one lane. A service, fault, wait,
page promotion or urgent stop can end admission early. The synchronous
call drains outstanding jobs before returning, so no worker retains the
owner's stack buffers when C# reconciles results and releases grants.

The [Browser bridge](../libfibercpu/src/browser_smp.cpp) checks ABI version
2, the 264-byte slice stride and the 216-byte kernel record before launching
any pthread. The CPU slice entry itself still uses version 1.

## Asynchronous syscall completion

Each task has a [Rust operation slot](../Fiberish.Kernel/src/task/async_op.rs).
Registration assigns a fresh ID. The managed observer captures that ID in
its callback. A matching wake makes the operation ready, and one claimant
calls `GetResult` outside the Rust lock. Rust publishes the 64-bit result and
permits one take. A late callback can reclaim a retired source without
writing guest registers or requeueing a replacement task. C# retains the
source, exception and other managed roots while the operation is live.

## Timer deadlines and disarming

Both time32 and time64 inputs round positive fractions of a millisecond
up to the next wheel tick. Conversion rejects an unrepresentable delay
before touching the active timer or the guest's old-value buffer. When
a representable delay would overflow the scheduler's tick counter, the
deadline saturates at the last tick.

A zero initial value disarms both timer types. The
[POSIX timer tests](../Fiberish.Tests/Syscalls/PosixTimerTests.cs) check
that the previous interval is returned in the old value and the stored
interval is cleared. The [timerfd tests](../Fiberish.Tests/Syscalls/WaitSyscallTests.cs)
check that a disarmed descriptor retains the supplied interval.

## Signal delivery and ID reuse

The scheduler queues signals from host threads until it binds an owner.
For a group signal it captures the members and their process epochs at
posting time. Delivery rechecks the identities, so a process that later
reuses a PID or joins the group cannot receive the old signal. Synchronous
owner calls such as TTY hangup still apply directly.

The [Rust coordinator](../Fiberish.Kernel/src/exit.rs) rejects duplicate
live task IDs. The managed scheduler publishes a task to the ready queue
after attaching its engine and installing its handlers. Cleanup paths
that hold a process or task check the registered object before removing
it. [Lifecycle regressions](../Fiberish.Tests/Core/SignalEpochRegressionTests.cs)
exercise late cleanup, failed construction, startup ingress and default
signal dispositions.

## Dispatch of ordinary ready tasks

The [owner](../Fiberish.Core/Core/KernelScheduler.ReadyLeases.cs) lends
the next contiguous prefix of the already ordered queue, up to one cohort.
The [Browser coordinator](../Fiberish.Kernel/src/resident/browser.rs)
can dispatch multiple eligible tasks to a free lane. If no eligible
candidate is available, a clean budget exit can continue the same target
up to four times within the admission window. The window controls new
submissions and does not interrupt an already running job. Candidates
must be runnable AArch64 threads at the same effective rank, in the same
process and shared MM, with no pending asynchronous work, custom handlers,
tracing, filtering or signal delivery. A near timer, queued ingress,
priority donation or foreground latency grace prevents admission. The
ordinary and parked-task plans are mutually exclusive.

Once all initial submissions succeed, a [Native worker](../Fiberish.Kernel/src/resident/cpu.rs)
can run one owned ready lease on the same thread before the first owner
`Advance`. The worker can switch when the initial cooperative AArch64
slice exhausts its budget without kernel activity or a pending stop.
Both slices share one completion ticket and retain separate results and
work counts.
A worker that finishes before submission completes returns its primary
result immediately. The owner handles later dispatches and inline execution.

The [guest test](../Fiberish.Tests/Core/NativeCpuLaneTests.cs) observes the
candidate's private futex wake through the bucket epoch before calling
`Advance`. [Pool tests](../Fiberish.Kernel/src/resident/cpu/tests/owned_leases.rs)
cover draining before and after the claim. Draining blocks new claims and
keeps both sets of buffers live until the in-flight job completes.

A primary that parks in a direct private futex wait can hand off to
one owned ready task if it is the first to publish the round's service
stop to the Rust pool. The C++ executor can set the shared service bit
before Rust sees the result. The pool orders competing requests by the
atomic exchange in Rust and leaves the shared bit set. The worker checks
the kernel wait ticket before claiming a task. The [guest test](../Fiberish.Tests/Core/NativeCpuLaneTests.cs)
observes a wake on that address before the first `Advance`. The owner
publishes the original waiter before draining the wake. The wait returns
zero at the instruction following the syscall without enrolling again.

A local futex plan can also use this one switch. The worker can take a
published wake after a clean budget exit, or after the primary directly
wakes a waiter on the plan's futex table. A service exit alone is
insufficient. The worker checks the [kernel record](../Fiberish.Kernel/src/vcpu.rs)
for a wake with no parked ticket before allowing the service stop bit.
An urgent stop or drain closes admission. The [local queue](../Fiberish.Kernel/src/lanes.rs)
checks the exact parked operation before the resumed slice runs. The
ordinary completion stays in the futex table for the owner to drain.

The [guest test](../Fiberish.Tests/Core/NativeCpuLaneTests.cs) runs a
private wait in an initial AArch64 round. The owner publishes the Rust
ticket and arms the asynchronous wait. In the next round the primary
wakes that waiter. The resumed guest saves the return value and executes
a second wake on the same address. The bucket epoch advances twice before
the owner calls `Advance` once to collect both results for that round.

A [Browser worker](../Fiberish.Kernel/src/resident/browser.rs) can also
run one owned ready lease in its initial job. All initial submissions
must have succeeded. If [channel setup](../libfibercpu/src/browser_smp.cpp)
delays the first guest instruction, the lane keeps its initial scheduling
inputs until the worker resumes and starts execution. No lease is claimed
while waiting. The primary may exhaust its budget cleanly or park on a
private futex. In both cases the worker checks the round deadline and
pending modules again before claiming a task. It releases the lease
lock before entering the candidate. The owner collects both results on
one ticket, including during drain. If candidate entry fails, the owner
keeps the primary work count and reports round failure.

The [Browser syscall handler](../Fiberish.Kernel/src/browser.rs) uses the
same service code for a park and a wake. A park can grant one switch only
when the result and slice agree, the kernel reports a wait ticket with a
nonzero mask and no wakes, and the service bit is the only live stop bit.
Under the lease lock the worker atomically closes admission before selecting
a candidate. The gate stays closed even if no route matches. An urgent stop
or drain that closes the gate first prevents the handoff. The worker keeps
the service bit set and returns the original wait ticket to the owner.

The [Chrome probe](../tests/browser/smp/probe.cpp) uses controlled entry
callbacks on real Wasm pthreads. Independent atomics identify the thread
that enters each callback before the first `Advance`. The probe reads
the borrowed work records only after terminal completion.

A second test starts a fresh pool and runs two AArch64 guests with
the interpreter. The primary executes only arithmetic and a branch.
Before calling `Advance`, the test observes the service bit set by the
leased guest's syscall. A single completion reports both workloads and
attributes the stop to the leased task on physical lane 0, virtual CPU 1.

When the primary executes `FUTEX_WAIT_PRIVATE`, the park itself sets
the service bit. The probe instead observes a release store by the
leased guest before the first `Advance`. After that call it checks that
the trace identifies the waiting task, the guest PC points past the
syscall, and X0 still holds the futex address. The probe then wakes the
original ticket and drains its completion exactly once.

The [Browser scheduler](../Fiberish.Core/Core/KernelScheduler.BrowserLeases.cs)
can lend an owned candidate the same futex table, private owner ID and
user address limit as its primaries. Rust checks all three values against
every active primary and verifies the lease generation before starting
any lane. The candidate's general kernel entry stays disabled. The
[syscall handler](../Fiberish.Kernel/src/browser.rs) accepts only
`FUTEX_WAKE_PRIVATE` under this grant. The table borrow lasts through
the join. The [owner](../Fiberish.Core/Core/KernelScheduler.AArch64Smp.cs)
publishes all new waits, drains wakes from both primaries and leased
tasks, then finishes the waits. A wake in the same round therefore
reaches the original ticket before the owner decides whether to suspend
the waiter.

The [Browser probe](../tests/browser/smp/probe.cpp) runs the wait and
wake in two AArch64 guests. Before the first `Advance`, it observes the
futex bucket epoch increase once as the guest issues the wake. After
the join it checks that X0 is one on the waking guest, the wait queue
is empty and the only completion carries the original wait ticket.

The owner can submit another job on a completed lane while other lanes
are still busy. A ready lease or a local futex wake
takes precedence over another slice of the current task. For shared
address spaces the owner can grant up to a million extra work units.
Rust checks the charged work, eight-slice limit and two-millisecond
window before admitting another compute slice. An admitted slice may
finish past these limits. A stop request or pending service can end
admission earlier.

For each Native or Browser ready lease, the Rust lease table retains the
registered task after checking its identity, epoch and queue position.
Selection checks the round generation, CPU mask and executor metadata,
then verifies that the task is still registered and Ready in that slot.
The table marks the slot claimed and releases its mutex before execution.
Urgent ingress and deferred primary service stop further dispatch when
observed. The owner expires the generation after joining, sorts the
claimed positions and removes only those tokens before completing any
guest services. Unclaimed tasks keep their original positions. The task
roots and generations stay local to the scheduler and never enter a
checkpoint.

Use `FIBERISH_TRACE_READY_LEASES=1` on Native or `smpProfile=1` on Browser.
The [switch guest](../tests/browser/smp/lease_switch.py) checks the guest
CPU masks, thread IDs and checksums. For SMP it requires a peer lane to
report nonzero charged work for two distinct workers in one submission.
Both adapters report only the first eligible switch per lane in a
given submission. Each adapter caps the trace at two samples per
physical lane across submissions. Use the ready lease
claim count to include tasks omitted from the trace.

## Local dispatch of parked tasks

The global FIFO remains single-writer. During a Native AArch64 SMP round,
workers also share [local dispatch queues](../Fiberish.Kernel/src/lanes.rs)
scoped to the futex table. These queues live for one round and reuse their
storage. The [owner](../Fiberish.Core/Core/KernelScheduler.LocalFutex.cs)
builds a plan only when the global FIFO is empty and the active slices
share a process and its MM. It checks the pending syscall and wait token
and synchronizes each admitted engine. Each route pairs a futex ticket
with the 64-bit asynchronous operation ID for that wait. It also carries
the task ID, registration epoch, task and CPU state identities, CPU mask,
preferred CPU and rank. Rust retains the registered task for the round.
Managed roots stay in a reusable array. Scanning sleepers and preparing
their engines costs time even on a round with no matching wake.

An untimed private wait becomes eligible two scheduler ticks after it arms.
This lets short exchanges keep using the existing path without repeatedly
switching between peers on a single vCPU. Timed waits, pending unmasked
signals, tracing, filters, real-time tasks, mixed execution and custom
handlers keep the owner path. A task pinned outside the active CPU mask
must also wait for the owner.

A worker claiming a futex ticket under the bucket lock also publishes its
approved slot to the preferred eligible CPU queue. At the end of its
ordinary slice Rust may take up to eight tasks per lane. It stops on an
empty queue, urgent ingress, callback failure or a replacement requiring
owner service. Each selection prefers the highest rank
and then local work. A worker can steal only within the task's CPU mask.
Rust locks candidate queues in ascending CPU order and releases them
before checking the ticket, task and CPU state against the slice request.
Under the task's async operation lock, Rust verifies that registration
remains live, the task is unqueued and the same operation is still parked.
It claims the Waiting task and marks that operation Claimed. A stale
notification produces no run record. Selection continues with the next
eligible candidate even when the slice has no Rust syscall entry.

Each slot can run once. The replacement uses the
worker's physical cache lane and a budget of 4,096 blocks. Rust can handle
a following SVC, including a new wait. Managed services and faults defer
to the owner. The optional continuation budget is off for these rounds.

The original wake stays in the completion FIFO. After all workers join,
the owner detaches each consumed wait without scheduling its continuation
or overwriting guest registers. It publishes new tickets before draining
callbacks, including when a resumed task waits again on the same key.
Unclaimed wakes resume normally. No extra runnable token, task pointer
or local scheduling plan crosses a checkpoint.

## Native verification

The macOS arm64 check used Rust 1.99.1 and .NET SDK 12.0.100-alpha.1.26604.107.
The commands below include the C++ build for a fresh checkout.

| Configuration | Passed | Skipped |
| --- | ---: | ---: |
| Rust debug and release, each | 240 | 0 |
| Native Release | 3244 | 1 |
| AArch64 SMP Debug | 3309 | 1 |
| i386 SMP Release | 3229 | 1 |
| AArch64 and i386 SMP Release | 3318 | 1 |
| NativeAOT AArch64 guest suite per vCPU count (1, 2, 4) | 15 | 0 |

The .NET suites use normal test parallelism. The single existing skip is
`NativeContainer_ImageBacked_StartStopStart_DoesNotLoseExecutable` because
its guest asset is outside the fixture. Snapshot integration tests cover
restoring process graphs, shared tmpfs and overlay mappings, open files and
blocked operations. The CLI guest suite checks live execution separately.
These are correctness checks. They do not measure GC or throughput changes.

## Reproduction

Use the SDK in global.json and the [native build prerequisites](build-presets.md).
The guest runner uses Zig to build static AArch64 musl ELFs in a temporary rootfs.

```sh
cargo test --locked --release --manifest-path Fiberish.Kernel/Cargo.toml
cargo clippy --manifest-path Fiberish.Kernel/Cargo.toml --all-targets -- -D warnings
dotnet test Fiberish.SilkFS.Tests -c Release
dotnet test Fiberish.Tests -c Release
dotnet test Fiberish.Tests -p:AArch64Jit=ON
dotnet test Fiberish.Tests -c Release -p:FiberI386Smp=true
dotnet test Fiberish.Tests -c Release -p:AArch64Jit=ON -p:FiberI386Smp=true
MACOSX_DEPLOYMENT_TARGET=14.0 CFLAGS_aarch64_apple_darwin=-mmacosx-version-min=14.0 \
    dotnet publish Podish.Cli -c Release -r osx-arm64 -p:AArch64Jit=ON -p:PublishAot=true -m:1
cli=Podish.Cli/bin/aarch64-smp/Release/net12.0/osx-arm64/publish/Podish.Cli
python3 tests/aarch64/native-kernel.py "$cli" --vcpus 1
python3 tests/aarch64/native-kernel.py "$cli" --vcpus 2
python3 tests/aarch64/native-kernel.py "$cli" --vcpus 4
SILKFS_PAGE_CACHE_MODE=Software python3 tests/aarch64/native-kernel.py "$cli" --vcpus 4
```

The runner also accepts a managed Podish.Cli.dll. The first guest exercises
thread identity, signal delivery, pipe duplication, epoll, eventfd, timerfd,
mprotect, fork, COW, wait and resource limit isolation in one process tree.
The [VFS and MM guest](../tests/aarch64/native-vfs-mm.c) runs on tmpfs,
the Hostfs root and a fresh SilkFS volume at `/data`. It checks shared offsets after dup, rename,
unlink before mmap, private and shared faults after close, fork, COW,
partial-page msync after the last close and a hole after partial unmap.
After the CLI exits, the runner reopens the
SilkFS database read-only with Python's sqlite3 module and verifies database
integrity, foreign keys and that only the root inode remains.
The [Hostfs guest](../tests/aarch64/native-host-io.c) reuses the pathname
and descriptor number of an unlinked file, then checks readv, a short pread
at EOF, shared position and independent contents through the surviving dup.
The [cold-read guest](../tests/aarch64/native-silk-read.c) starts twice
with software caching. The first boot persists a 24 KiB external file.
The second boot checks separate pages via read, pread and mmap after
closing the descriptor. The runner verifies the payload size between boots
and checks the database again after unlink.
The futex guest checks masked waits,
CMP_REQUEUE, WAKE_OP and cross-process
shared mapping identity after fork. Eleven stress cases then cover oversubscribed compute, futex,
first-touch faults, FD operations, clocks and identity reads.

For a dispatch microbenchmark, build `tests/aarch64/smp-syscall-stress.c` with
the same Zig flags as the runner and pass `identity 200000`. Four guest
threads each check gettid and getpid 200,000 times. The expected checksum is
2,000,000. For a blocking comparison use `smp-futex-stress 10000 queued`
with checksum 50,005,000. Build the CLI from `main` in a separate
worktree using the same SDK, architecture and publish options as this
branch. Record both commit IDs. Run the same guest ELF on each CLI with
four vCPUs and region JIT. Discard one warmup per variant and
alternate the order of paired runs. The printed time covers the guest loop
through thread joins, excluding CLI startup.

The `queued` mode requires one registered wait per iteration. The
`handoff` mode requires registered waits in both directions, retrying
empty wakes and periodically yielding for single-vCPU progress. With
10,000 iterations it must report `futex-check=50005000 woken=20000`.
The guest checks the payload after each handoff. Which wakes can finish
before a join depends on host scheduling.

Run `smp-futex-stress 100 parked` on
four vCPUs. The producer sleeps for 4 ms before each wake while a third
thread remains runnable. The guest reports the mean wake-to-acknowledgement
interval in `wake-ack-ns`, including clock reads, retries and scheduling.
The separate elapsed time includes the sleeps. The expected checksum is
5,050. Use the median of repeated paired runs. Compare the default,
`queued` and `handoff` modes separately to check short-wait regressions.

For a fan-out measurement, run `smp-futex-stress 100 batch` with four
vCPUs. Eleven receivers alternate two futex keys so a retry cannot wake the
same receiver twice in one iteration. The guest checks each receiver's
payload and checksum. The reported `batch-ack-ns` covers wake retries and
the last acknowledgement, excluding the 4 ms pre-wake sleep. The pinned
scheduler tests separately assert the eight-task limit and owner fallback.

### Historical resident worker comparison

An osx-arm64 NativeAOT run at d303e245 used four vCPUs with region JIT.
The numbers below are medians of nine paired runs after one warmup per
variant, alternating launch order. Both variants include the same VFS and
VMA changes. The switch varies both the worker loop and the replacement
limit, so this measurement cannot attribute a change to either alone.

| Guest workload | Managed loop, one replacement | Resident loop, up to eight |
| --- | ---: | ---: |
| 100 batches of 11 receivers, mean wake to last acknowledgement | 59.662 µs | 33.731 µs |
| 100 parked waits, mean wake to acknowledgement | 10.350 µs | 10.177 µs |
| 10,000 default iterations, elapsed | 17.197 ms | 17.215 ms |
| 10,000 bidirectional handoffs, elapsed | 59.538 ms | 53.967 ms |
| 10,000 queued iterations, elapsed | 50.704 ms | 50.219 ms |

These are single-host observations. They do not measure GC pauses, memory
use, filesystem performance or the cost of VMA property access.

### Historical ordinary ready task comparison

Build [smp-ready-stress.c](../tests/aarch64/smp-ready-stress.c) with the
same runner flags. Run `smp-ready-stress 15000000` with region JIT on the
two builds. Eight workers compute independent
recurrences. The guest verifies each result by repeating it serially after
the timed section. The expected checksum is `e1bed9de60c48ec9`.

At 100f8f3d on osx-arm64 NativeAOT, nine alternating pairs after one
warmup per mode gave the following median elapsed times.

| vCPUs | Owner admission only | Ordinary leases |
| --- | ---: | ---: |
| 2 | 141.666 ms | 141.785 ms |
| 4 | 67.646 ms | 67.633 ms |

In separate traced runs, workers claimed 1,416 of 1,444 offers on two
vCPUs and 1,435 of 1,453 offers on four. Both controls logged zero offers.
The elapsed differences are below 0.1%. This workload confirms dispatch
and checksum parity without establishing a throughput gain.
