# Native and Browser Rust kernel migration plan

[Current ownership and reproduction steps](native-rust-kernel.md)

[B29–B38 plan for independent Rust workers, asynchronous host services and Binder](native-rust-workers.md)

The target is a shared Rust scheduler, VFS, filesystem implementations and
memory manager. During migration C# hosts sessions, drivers and managed
object lifetimes. JavaScript supplies browser platform APIs. The C++
execution engine, JIT and low-level MMU primitives remain consumers of kernel
decisions. Every Browser build shares the Rust futex, descriptor and
task-to-table registries, name lookup, directory caches, inode lifecycle,
mount topology, inode page indices, shmem storage and open file descriptions
with Native. [Browser AArch64 SMP](browser-rust-syscalls.md)
dispatches eligible SVCs on the Worker whenever a parallel round runs.
Rust stores task and process registrations, task status and the ready queue
on both targets. The managed scheduler still initiates Browser admission,
selects the tasks for each round and coordinates completion, VFS drivers
and address-space changes. This describes the B28 implementation. The
next phase moves all guest scheduling and parallel kernel coordination
into Rust. C# becomes an asynchronous host service endpoint. Rust also
owns Binder transactions, object lifetimes, waits and checkpoint state.

## Browser progress

| Batch | Working path | Remaining boundary |
| --- | --- | --- |
| ABI | Generate selected C# imports, C++ declarations and round layouts from Rust | Check handwritten struct and enum layouts separately |
| 1 | Direct identity results under the existing scheduler admission checks | Tracing, observers and filtered tasks stay on the owner |
| 2 | Scheduler queries and wall or monotonic clocks with a bounded guest store | Faults, alias invalidation and multi-page writes require the owner |
| 3 | Shared futex table, private comparison, park and wake | The owner joins lanes to adopt waiting tasks and deliver callbacks |
| 4 | Shared descriptor table and atomic per-slot CLOEXEC updates | The owner protects the base table and driver references |
| 5 | Round-local dup, F_DUPFD, F_DUPFD_CLOEXEC, close of temporary copies and bounded pread64 on resident memfds | The owner publishes surviving copies, unpins buffers and handles base descriptors, mapped files, writes and driver callbacks |
| 6 | Cross-round non-final close, same-round FD reuse and reads within the first four resident memfd pages | Only a live original description can authorize closing a published copy. Guest output must fit one pre-granted stack page |
| 7 | [Per-syscall service profile](browser-rust-syscalls.md#按系统调用定位停轮) counts direct calls, classifies deferred calls and measures owner work | Joined round time includes reconciliation. Driver counts cover file read/write and ioctl dispatch |
| 8 | Shared Rust file-read completion policy, Browser VMA generations, stale fault and memfd invalidation regressions | Worker grants still end at the join. Async I/O, mappings, invalidation and final close stay on the owner |
| 9 | [Queued OPFS cold reads](browser-rust-syscalls.md#silkfs-外置文件异步读取) for external SilkFS payloads, including file-backed faults, with Rust tickets and scheduler wakeups | The scheduler owner publishes pages. Batch 21 lets AArch64 lanes submit eligible reads. Batch 17 extends this path to payload mutations. Batch 19 queues metadata publication |
| 10 | [Shared VFS](browser-rust-syscalls.md#共享路径解析与挂载) on wasm32 covers raw path bytes, symlink traversal, namei policy, directory records, dentry cache, inode references, aliases, superblocks and mounts | The Browser scheduler owner runs the walk, invokes drivers, checks permissions and publishes managed objects. Worker lanes still join for pathname operations |
| 11 | [Shared tmpfs and memfd](browser-rust-syscalls.md#tmpfs-与-memfd) use a Rust inode length, growth reservation, seal set, mount budget and sparse page transfers. Both targets share the Rust page index, shrink and writeback plans | The owner coordinates append, acquires pages and publishes dirty and mapping effects. Direct Worker access retains the existing bounded memfd read grants |
| 12 | [Shared file offsets](browser-rust-syscalls.md#共享文件偏移和向量读写) and Rust I/O completion for scalar and vector transfers. AArch64 Workers also handle bounded resident memfd read through dup aliases | The owner handles vectors, writes, lseek, missing grants, busy offsets, faults and driver effects |
| 13 | [LayerFS](browser-rust-syscalls.md#layerfs-镜像读取) shares Rust path and child indexes across both targets. Browser uses a Rust window cache and coalesces identical async range misses | The scheduler owner polls HTTP streams, manages task subscriptions and publishes results. Image parsing, OCI merging and synchronous boot reads stay in the host adapter |
| 14 | [OverlayFS](browser-rust-syscalls.md#overlayfs-复制与重命名) shares Rust copy-up staging, whiteout state, marker decoding, rename validation and publication decisions | The owner still calls the upper driver, merges directory entries, rebinds open files and migrates mappings. Async lower reads release the namespace gate |
| 15 | [SilkFS](browser-rust-syscalls.md#silkfs-元数据和持久化) shares Rust mount validation, orphan recovery plans, raw name indexes, link accounting, quota, payload selection and flush ordering | C# still holds the per-volume session gate and calls the payload driver. Batch 17 queues guest payload writeback |
| 16a | [Rust SQLite store](browser-rust-syscalls.md#silkfs-和-rusqlite) owns connections, schema checks, migration, cached statements and complete metadata transactions | The managed adapter sends typed operations and decodes owned results. Batch 19 isolates SQLite and its OPFS handles |
| 16b | [Shared host I/O](../Fiberish.Kernel/src/io_queue.rs) bounds requests and bytes, preserves per-file barriers and delivers keyed completions | Browser OPFS and Native SilkFS software-cache misses use the queue. Batch 18 supplies dedicated Native workers |
| 17 | [Queued OPFS mutations](browser-rust-syscalls.md#silkfs-外置文件异步写回) cover guest opens, writes, truncation, flush, explicit close and unlink. Rust orders barriers and retries redirtied pages | The scheduler submits requests and publishes state. Synchronous metadata requests, volume recovery and teardown can still block it |
| 18 | [Dedicated Native workers](native-rust-kernel.md#dedicated-native-io-workers) run SilkFS Software payload I/O and Hostfs cold vector reads and durability barriers | Native Auto and HostMapped retain mapped I/O. Hostfs opens and writes can still occupy the owner. Batch 20 queues eligible cold faults |
| 19 | [Native connection threads](../Fiberish.Kernel/src/silk_db/executor.rs) and [Browser volume workers](../Podish.Browser/frontend/public/podish-silk-worker.mjs) own SQLite from open to close. Queued flush and orphan removal submit whole transactions | Synchronous reads, namespace edits, inline transitions and shutdown wait for the same FIFO. SQLite requests still originate on the owner |
| 20 | [Shared file mapping policy](../Fiberish.Kernel/src/mapped_io.rs) covers restartable page reads, msync and writeback ranges. [SilkFS](browser-rust-syscalls.md#共享文件映射和-msync) tracks dirty generations and queues range barriers. Native Unix Hostfs workers prefetch eligible mapped pages | The scheduler snapshots dirty mappings and installs pages. Hostfs writable shared faults, synchronous unmap and teardown can still occupy it |
| 21a | [Browser AArch64 Worker submissions](browser-rust-syscalls.md#worker-提交整页定位读) reserve real per-volume tickets for aligned 4 KiB pread64 on external SilkFS files | The owner validates and adopts cold reads, dispatches OPFS, parks the task and copies out. Shared offsets, vectors, writes and mapped faults still enter through the owner |
| 22 | [Shared task state and ready queues](browser-rust-syscalls.md#共享任务状态和就绪队列) use Rust for PID/TID lookup, wait generations, queue membership, priority inheritance, aging and CPU placement | The owner supplies scheduling inputs, holds managed references and claims dequeued tasks. Browser workers still join every round |

The [paired guest measurements](browser-rust-syscalls.md#chrome-对照) compare
the current branch with a separate build of `main`. Keep service profiling off
for timings. Before granting a second output page, prove that both destination
translations and all writable aliases remain valid until a single commit.
Continue testing cancellation, final close and signal restart. Use the
per-syscall profile to select further parallel operations for real workloads.

## Independent Browser scheduling

Use [one Rust vCPU runtime](#shared-rust-vcpu-runtime) for Native and Browser.
A vCPU should be able to park its current guest task and run another eligible
task while unrelated vCPUs continue. The host services asynchronous driver
requests. Each lane in an SMP pool, including lane zero, has a dedicated
thread. Measure host CPU cost separately from guest work.

| Batch | Deliverable | Evidence required |
| --- | --- | --- |
| 22 (landed) | Share Rust task and wait state, run queue membership, priority inheritance, aging and CPU placement across Browser and Native | Reject duplicate admission and stale generations. Exercise TID reuse, priority, affinity, repeated waits, exit and checkpoint queue order on both targets |
| 23a (qualified) | Test Rust thread creation, wake, JS message delivery and shutdown on the shipping toolchains | Chrome receives peer modules through a resumable pthread entry. Explicit lane cleanup survives repeated startup, partial failure, timeout and stop during pending JS traffic |
| 23b (landed) | Extract one Rust worker state machine, completion protocol and pool lifetime | Tests cover inline and hosted lanes, cancellation, failed siblings, stale resumes, partial startup and joining all started peers |
| 23c (landed) | Invoke the versioned CPU slice entry from Rust | AArch64 on both platforms and Native i386 and mixed cohorts. Tests check PC, service results, faults, charged work and urgent stops |
| 23d (landed) | Move thread creation, dispatch and teardown into the shared Rust pool on both platforms | The managed thread pool and C++ pthread owner are gone. Chrome probes cover JIT module reuse, startup rollback and teardown |
| 23e (landed) | Share ready leases and bounded per-CPU dispatch for eligible AArch64 tasks | The switch guest records two worker TIDs with positive work on one lane in one submission on Chrome and NativeAOT at 2, 3 and 4 vCPUs. Each cohort still joins |
| 24 (landed) | Park and resume Rust syscall operations by task and operation ID | Tests race registration, wake, retirement and TID reuse. Browser guests exercise delayed OPFS, signal restart, exit and live checkpoint restore |
| 25 (async ioctl and SMP pool landed) | The host service owns queued async driver calls and each SMP lane has a dedicated thread | A guest exits while an ioctl remains pending. Tests exercise cancellation, saturation, partial startup, full four-worker capacity and teardown. Measure host CPU cost separately |
| 26 (shared timer and signal state landed) | Native and Browser share the Rust timer wheel, timerfd state, signal queues, restart policy and exit epochs. The owner builds guest frames and wakes tasks. | [Lifecycle tests](../Fiberish.Tests/Core/SignalLifecycleTests.cs) cover stale signals after ID reuse. [Guest clock tests](../Fiberish.Tests/Syscalls/WaitSyscallTests.cs) check absolute deadlines immediately after wakeup. The [safe points guest](../tests/browser/smp/safe_points.py) checks timerfd order and counts. |
| 27 (backing page retirement) | Protect backing pages across SMP execution and mapping changes with Rust reader epochs and per-address-space invalidation acknowledgments | [Lifetime tests](../Fiberish.Tests/Memory/MemoryLifetimeTests.cs) check unmap from sequence zero, fixed replacement, executable page discard, peer acknowledgment, fork and teardown. The safe points guest checks data and code reuse. |
| 28 (independent completion and AArch64 renewal) | Keep eligible compute tasks running across budget exits without a routine all-lane rendezvous. Drain before changing shared grants, handling owner services or checkpointing. | Verify same-generation progress, ready-lane fairness, urgent stop and [live checkpoint](../tests/snapshots/test_browser_smp_live_checkpoint.py) at 2 and 4 vCPUs. |

Track task switches per owner visit, time spent waiting for peers and host
service latency separately. Compare performance only against a separate
build of `main`. Keep the existing join while resources still have round-scoped
lifetimes. Resume filesystem expansion below as the scheduling protocols land.

### After B28

Follow the [independent worker plan](native-rust-workers.md). The first
end-to-end milestone holds a real host reply while its requesting lane
executes a different guest, a peer continues, and Rust handles the reply
without a managed scheduling pass. A second milestone runs Binder IPC
with the managed service loop deliberately stalled. Require both on Native
and Browser. Keep the filesystem provider work under FS-29.

### Shared Rust vCPU runtime

The unit of parallelism is a long-lived vCPU thread per active lane. Guest
threads are schedulable tasks, free to migrate within their CPU masks. Each
emulator session owns its own pool. Rust owns creation, work publication,
parking, wakeup, task claims, completion, stop and join. Keep the platform
boundary small enough to run the same scheduling code on both targets.

| Component | Responsibility |
| --- | --- |
| Rust kernel | Extend [resident.rs](../Fiberish.Kernel/src/resident.rs) with pool ownership and a resumable worker loop. Reuse [leases.rs](../Fiberish.Kernel/src/leases.rs), [lanes.rs](../Fiberish.Kernel/src/lanes.rs) and the shared ready queue |
| Native thread adapter | [Rust threads](../Fiberish.Kernel/src/resident/threads.rs) own their join handles. The [managed adapter](../Fiberish.Core/Core/KernelScheduler.NativeCpuPool.cs) pins requests, results and task roots until completion |
| Browser thread adapter | Start and join Emscripten pthreads from Rust using the prewarmed Worker pool. Bind each lane to its pthread, TLS, Wasm instance and JIT channel for its lifetime |
| C++ engine and JS | Execute a bounded slice, poll interrupts, manage MMU and JIT resources, and deliver browser module messages. Expose lane operations from [browser_smp.cpp](../libfibercpu/src/browser_smp.cpp) without a second scheduler |
| C# host | Start and stop the session, root managed objects, prepare grants and handle structured requests. Keep driver and checkpoint coordination here while batches 24–28 move the remaining decisions |

**Thread entry and browser progress.** The [Chrome thread probe](../tests/browser/smp/thread_probe.rs)
links into the standalone shared CoreCLR SMP test. The prewarmed pthreads
supported Rust thread creation, parking and joining. A parked standard
thread received its queued WebAssembly module only after returning to JS.
The resumable pthread entry received three modules on the same lane and
handled timeout and stop. Use Rust `std::thread::Builder` on Native and
a Rust-controlled Emscripten pthread entry on Browser. Explicitly release
lane resources on their owning thread before it exits. The pinned Wasm
toolchain did not run Rust TLS destructors automatically in this test.
Never unwind through the ABI or retain a Rust stack borrow across a JS
yield. Bind resume callbacks to an owned pool generation and lane,
cancel or drain them before join, and reject stale callbacks.

Run the probe with `python3 -B tests/browser/smp/run.py --root "$HOME/.podish/toolchain/browser-shared" --repeat 2`.
The [worker progress guest](../tests/browser/smp/worker_progress.py)
also checks 288 registered futex wakes, affinity, signal restart and task
retirement on both hosts. It passes with owner dispatch and therefore
cannot establish independent scheduling by itself.

Run `python3 -B tests/browser/smp/lease_switch.py "$wwwroot" --cli "$cli" --vcpus 1 2 3 4`
to check in-submission dispatch. Each worker runs long enough to cross the
Browser slice budget before entering the next barrier. The runner checks
affinity, per-thread checksums and charged work for both tasks. An offered
lease alone does not establish a switch. This probe leaves the separate
question of independent lane retirement to batch 28.

**Pool size.** Native SMP starts N named Rust threads. Browser SMP uses
[prewarming](../Podish.Browser/native/smp-worker.js) to make N pthreads
available before synchronous startup. The [strict pool](../Podish.Browser/native/browser-smp.targets)
reserves a 4 MiB stack per pthread. Moving lane zero off the owner adds
one Worker and one stack reservation, including at four vCPUs. The single
vCPU path stays inline. Browser i386 still runs single-core. OPFS handles
remain on the I/O worker. The standalone Chrome test checks pool occupancy,
partial startup rollback, lane-zero JIT reuse and idle shutdown.

**Managed drivers.** The [host service](../Fiberish.Core/Core/KernelScheduler.HostService.cs)
retains file and task references. The [Rust FIFO](../Fiberish.Kernel/src/host_service.rs)
owns up to 16 tickets including the active request. One driver runs at a
time. The scheduler starts the call outside the queue lock. A pending
ValueTask lets other guests run. Synchronous driver work before yielding
can still occupy the host. Binder keeps its checkpointable wait protocol.
[Queue tests](../Fiberish.Tests/Core/HostDriverQueueTests.cs) use a real
guest ioctl and hold its reply until a second guest exits.

**Independent completion.** A [pool ticket](../Fiberish.Kernel/src/resident/pool/completion.rs)
identifies the pool, lane and submission generation. A lane needs its
previous completion consumed before resubmission. Taking any ready
completion rotates the search past that lane, including across bit 63.
Taking a specific ticket leaves the cursor unchanged. A quiescence request
closes admission while the owner drains outstanding tickets. Pool tests
exercise retirement and resubmission with a held sibling. The [Browser
probe](../tests/browser/smp/probe.cpp) drives the Rust adapter with
controlled CPU callbacks. It checks all 20 ordered pairs at 2–4 vCPUs.
The second callback observes the first job's published work before
releasing the held peer. A separate case activates only lane 1 in a
three-lane pool and checks that the two idle slots remain untouched.

On Browser, `AArch64_BeginBrowserRound` borrows the pinned arrays until
`AArch64_AdvanceBrowserRound` reports a drained result. The owner validates
task and engine identities before launching the first job. Rust keeps a
copy of the identities and CPU masks so a claim never reads a sibling's
live kernel state. A worker can take a fresh job while another remains
busy. The managed owner checks urgent ingress, pending host callbacks,
stop requests and approaching timer deadlines between completions.
It defers guest callbacks and memory changes until the last job drains.

The production probe holds a promoted page's pair lock and runs a real
AArch64 guest on two and four lanes. Lane zero finishes while a peer is
waiting to execute a wide load. The owner observes progress and a pending
ticket before releasing the lock, then verifies the peer's final store.
Other checks cover reentrant calls, invalid CPU placement before dispatch,
destroy with an active ticket and rejection of old tickets after recreation.
The [service profile](browser-rust-syscalls.md#按系统调用定位停轮) counts
intermediate owner returns and urgent drains separately.

The [Native tests](../Fiberish.Kernel/src/resident/cpu.rs) hold a peer
while another lane continues its current task or steals an eligible
ready task. They also exercise urgent ingress and expiration of the
continuation window. Native uses `fk_cpu_pool_begin_v2` and
`fk_cpu_pool_advance_v1`. A process-wide counter prevents a generation
from being accepted by another pool. [Managed tests](../Fiberish.Tests/Core/NativeCpuLaneTests.cs)
exercise stale advances, reuse after release and disposal with a live job.
The mixed i386 owner still stops AArch64 peers before invoking a managed
callback.

Both adapters allow one active submission per pool. Mode 0 checks for
one completion, mode 1 waits for one, mode 2 stops new dispatches
and drains existing jobs, and mode 3 waits for one with permission to
renew that job. A Native inline lane can execute one step
during a check. An invalid ticket or mode returns `-1` without releasing
anything. Pending results `2` and `3` distinguish no progress from one
retired job. Only failure `0` and success `1` permit releasing the buffers.
If an exception leaves a valid ticket outstanding, the owner requests an
emergency drain. If the ABI cannot confirm that all workers have stopped
using those resources, the host terminates to prevent unsafe reuse.

**Renewal.** The owner can grant mode 3 to a full AArch64 SMP cohort
running one process and address space without a lease or futex plan.
For a clean budget exit with positive work, Rust may issue one new ticket
for the same task on the same lane beyond the ordinary continuation
limits. The CPU keeps its per-slice budget. Each call returns control to
the owner. Once any lane retires without another ticket, only bounded
continuations remain available in that submission.

The owner checks for queued work, pending host operations, timers,
interactive work, stop requests and run deadlines between completions.
Browser also checks pending interrupts without consuming them or updating
the JIT cache. Withdrawal triggers an urgent drain. Tracing, stepping,
CPU time accounting and mixed-ISA execution keep their existing bounds.
The scheduler drains before publishing managed effects, changing shared
mappings, tearing down a process or capturing a checkpoint. Independent
managed submissions with overlapping grants remain outside this protocol.

The [Native pool test](../Fiberish.Tests/Core/NativeCpuLaneTests.cs)
requires 32 consecutive advances under one generation. The [scheduler
tests](../Fiberish.Tests/Core/NativeCpuRenewalTests.cs) cover deadline
expiry, queued work and urgent ingress. The Browser probe holds a sibling
while a fast lane completes at least 12 fresh jobs. The [Browser renewal
guest](../tests/browser/smp/renewal.py) exercises the published scheduler
with two and four vCPUs. It verifies each worker's checksum and requires
a positive `renewal_advances` count in both configurations. The scheduler
increments it when mode 3 processes one completion and jobs remain in
flight. A call can retire a job without renewing it.

**Execution boundary.** Implement one versioned slice request and result
contract with target-specific CPU entry points. Include task identity,
dispatch generation, physical lane, pinned CPU context, address-space
generation, budget and stop signal. Return consumed work and a typed exit
for yield, service, wait, fault, stop or failure. Preserve the advanced PC
for a consumed SVC and the retry PC for a fault. Check ABI sizes on wasm32
and Native. Use opaque handles and explicit lifetimes. The [Browser
pool](../Fiberish.Core/Core/KernelScheduler.BrowserSmp.cs) owns pinned
arrays for primary slices, candidates and the lease plan. Each submission
clears all slots, including inactive lanes. Profile counters stay pinned
for the scheduler lifetime. A stable address alone cannot extend a task,
file table or memory grant beyond its owner's lifetime.

**Ownership and stop.** Keep the global queue single-writer during batch
23. Grant workers a bounded ordered subset. Validate task identity, lease
generation and CPU eligibility at claim time. Reconcile each claim once
and preserve the order of unused entries. Publish the result before waking
the consumer. Do not hold queue locks across CPU execution, JS callbacks
or host calls. Stop closes admission, cancels unclaimed work, interrupts
running lanes, drains callbacks, joins started peers and then releases
engine and managed roots. Use the same teardown after partial startup.
Checkpoint only logical task and wait state. Issue fresh leases on restore.

**Acceptance.** Keep the round join through the pool cutover. In 23e,
require a trace showing two distinct guest tasks executed by the same
worker under one owner submission. Run the [ready queue guest](../tests/browser/ready_queue.py),
JIT channel tests, OPFS cancellation, snapshot restore and Native mixed
SMP tests. Measure owner visits, worker switches, idle wake latency,
stop latency and time blocked at joins. Retire each superseded execution
path in the same cutover. Use a separate build of `main` for comparisons.

## Browser filesystem migration

Move filesystem state and decisions into Rust shared memory. A vCPU should
be able to complete a cache hit locally once the guest buffer and descriptor
are protected. On a miss, park only the requesting task and submit work to
the relevant backend. Keep browser handle ownership in the I/O worker.
Do not serialize path resolution or cache hits through that worker.

| Batch | Deliverable | Evidence required |
| --- | --- | --- |
| 9 | Bounded Rust I/O submissions, completion by ID, cancellation and scheduler wakeups. Start with cold external SilkFS payload reads on OPFS | A delayed worker read lets another guest task progress. Reject stale replies and cover saturation, signal restart, timeout and teardown |
| 10 | Expose the existing Rust VFS, namei, dentry and mount state on wasm32 | Check path traversal, symlinks, mount lifetime and descriptor reuse across lanes |
| 11 | Move tmpfs and memfd inode contents and operations to Rust | Exercise sparse files, seals, truncation and concurrent append |
| 12 | Share the Rust page cache and open-file offsets for read, write, readv and writev | Exercise shared offsets, partial transfers, alias invalidation and parallel resident hits |
| 13 | Move LayerFS immutable OCI lookup, caching and miss coalescing to Rust | Delay HTTP range replies, cancel one reader and reject stale data |
| 14 | Move OverlayFS copy-up, whiteouts and rename to Rust | Check atomic visibility, concurrent readers and failure during copy-up |
| 15 | Move SilkFS metadata and payload policy to Rust, preserve the existing /data format | Isolate SQLite and OPFS host calls, verify quota, journal and fsync ordering, crash recovery and reopening existing volumes |
| 16a | Remove the managed SQLite driver. Use rusqlite on Native and Browser | Test schema v2 rejection, v3 migration, v4 compatibility, rollback and reopening a volume across the driver change |
| 16b | Generalize the Rust read queue into bounded submission and completion queues shared by both platforms | Exercise queue and byte limits, wakeups, cancellation, duplicate completions and teardown with a delayed backend |
| 17 | Queue OPFS opens, writes, truncates, removals and flushes on the payload worker | Delay a flush by 500 ms. Unrelated guest work must progress. Preserve short writes and ordering through close |
| 18 | Add bounded Native I/O workers for SilkFS and Hostfs using the same requests | Verify descriptor reuse, partial transfers and parallel work on independent files with a stalled flush |
| 19 | Move each SQLite connection and its VFS handles to a storage executor. Submit whole transactions | Check WAL recovery, exclusive volume ownership, commit ordering, cancellation before execution and completion after task exit |
| 20 | Unify file-backed mmap faults, dirty tracking and writeback | Race faults with truncate, unmap, fork, msync and final close. Preserve writes that race an older flush |
| 21a | Submit protected, one-page positioned reads from AArch64 vCPUs | Check descriptor reuse, destination protection, signal restart, exit and checkpoint admission |
| 21b (deferred) | Extend submission to partial and multi-page reads. Give shared offsets a versioned lease before extending read | Measure the owner path, test short transfers and lseek races, and verify a live multi-vCPU checkpoint with pending I/O before widening grants |
| FS-29 | Migrate remaining filesystem providers including procfs, devpts and FUSE | Validate guest boot, cancellation, checkpoint and restore across providers |

Never retain guest pointers across suspension. Revalidate the destination and
file identity before publishing data. Bound queued and active resources, keep
a unique ticket per request and retire it exactly once. On exit or checkpoint,
drain or cancel live requests before releasing their owners. Keep transport
completion separate from task scheduling so backends can share the contract.
Measure direct hits, deferred calls and owner time with service profiling.
Use only a separate build of `main` for performance comparisons.

The [three-boot OPFS guest](../tests/browser/opfs_mutation.py) forces a
short write and holds the first subsequent flush for at least 500 ms.
The parent process completes tmpfs I/O before release. Reopen, shrink, extension and
removal verify the durable contents and the number of external files. This
test establishes scheduler progress. The single Browser payload worker still
processes requests in order, so a stalled operation can delay another OPFS file.

Batch 18 shares four [Native workers](../Fiberish.Core/Core/NativeHostIoTransport.cs)
between volumes. [Hostfs tests](../Fiberish.Tests/VFS/HostfsPageCacheWritebackTests.cs)
block the first file's flush and complete I/O on a second file after descriptor
reuse. Hostfs retains the original file handle while the guest waits.

Batch 19 separates SQLite execution from the payload queue. Run the
[three-boot guest](../tests/browser/opfs_mutation.py) with `--stall-metadata`
to hold the first inode update after the short write. The sibling must
complete tmpfs I/O before the commit and fsync must wait for the result.
[Native tests](../Fiberish.Tests/VFS/NativeSilkPayloadReaderTests.cs) also
retire a parked task and verify that a later flush persists the pending change.
The [Native WAL test](../Fiberish.Kernel/src/silk_db/store.rs) opens a copy
captured during an uncommitted write. The [Browser smoke test](../tests/browser-storage/opfs_handle_smoke.py)
kills the worker with a partial WAL frame. Both check the last committed state.
Keep testing [SilkFS recovery](browser-rust-syscalls.md#silkfs-元数据和持久化)
against a volume populated by the previous release.

Batch 20 retains the file mapping for every selected fragment before
releasing the MM gate. The [Browser msync guest](../tests/browser/opfs_msync.py)
holds an OPFS write while the parent updates the same page after fork.
The guest closes the fd before faulting and checks the bytes on a new boot.
The [Native tests](../Fiberish.Tests/Syscalls/AsyncMappingReadTests.cs)
retire the caller between two mapped ranges and deliver a late completion.

Batch 21a uses four metadata-only slots within the existing ticket and byte
limits. The [lane guest](../tests/browser/opfs_lane.py) holds the first OPFS
read while a sibling replaces the fd, revokes write access, interrupts the
reader or kills the child. The [queue test](../Fiberish.Tests/Core/HostIoQueueTests.cs)
checks checkpoint eligibility separately for two outstanding reads. The live
Browser checkpoint fixture currently uses one vCPU and a temporary overlay.
Keep host page installation and guest copyout on the owner until a grant
covers the exact mapping generation, page and file.

## Native delivery sequence

Each row can proceed in parallel across columns. Require the previous row's
interfaces and lifetime tests before allowing a worker to mutate the newly
migrated state directly. The three columns advance independently. See the ownership audit below.

| Batch | Scheduling | Generic VFS | Memory management |
| --- | --- | --- | --- |
| 1 | Resident Rust worker loop, bounded per-CPU dispatch of approved futex sleepers, owner reconciliation | Mount namespace membership and lookup, byte-keyed dentry child index | VMA scalar metadata, partial unmap, subrange copy for protection and advice |
| 2 | Give worker queues generation-checked leases on ordinary runnable tasks. Keep expiry, urgent stop and an owner rendezvous for unsafe work | Move dentry and inode identities, positive and negative cache lifetime, rename, invalidation and mount pins into Rust | Plan split, merge, grow, remap, protection and advice as address-space edits. Validate before updating attachments, account limits and publish a mapping generation |
| 3 | Replace per-slice managed callbacks for eligible tasks with a Rust to CPU execution interface. Return structured service requests for fallback | Implement component walking, symlinks, dot-dot and mount crossing, creation and permission policy, dirfd and namespace boundaries | Own anonymous objects, physical page allocation and refcounts, reverse mappings, pinning, reclamation and fault publication |
| 4 | Route asynchronous driver and pager completions to Rust by request ID, with cancellation and exactly-once delivery | Own open file descriptions, offsets, generic I/O, descriptor lifetime, locks, poll and final close. Use C# drivers until each provider moves to Rust | Own shared backing, page cache, dirty tracking and writeback. Handle fork, COW, file faults and truncation with VFS backing IDs |
| 5 | Quiesce queues and replay pending work across signal, exit, exec and checkpoint boundaries | Finish VFS syscall translation and checkpoint reconstruction, remove duplicate Native host policy | Finish memory syscall translation, JIT invalidation coordination, accounting and checkpoint reconstruction. Remove duplicate Native host state |

## Ownership audit

- **Scheduling** — [B30 controlled Rust sessions](../Fiberish.Kernel/src/exit/controlled.rs)
  let each worker select and run multiple tasks under separate execution
  tickets and memory guards. Production guest engines still use B28 managed
  selection, round-scoped grants and a final rendezvous.
  [B29–B38](native-rust-workers.md) moves selection, service completion,
  Binder and resource ownership into Rust and removes that dependency.
- **VFS** — The Native Rust path covers name resolution and mutation
  policy, directory iteration, mount and inode lifetimes, open descriptions,
  task file tables, descriptor reuse, offset serialization, generic transfer
  decisions, file locks, pipe accounting, FIFO rendezvous, event readiness
  and checkpoint identities. C# supplies driver calls, references to
  managed objects, guest-buffer access,
  scheduler wakeups and serialization.
- **Memory** — Rust owns region labels, heap state, mapping edits, sparse
  transfers, object attachments, fault and COW decisions, physical page
  and cache directories, reverse mapping, host window leases, lock runs,
  quota, pressure, writeback, invalidation plans and snapshot page IDs.
  C# retains the backing objects, synchronizes their publication with native slot changes, executes
  I/O and copies bytes. The C++ MMU installs translations and the JIT
  applies invalidations.

The [verification matrix](native-rust-kernel.md#native-verification) records
the Native regression and guest runs. The
[module table](native-rust-kernel.md#ownership) describes the Native boundary. Managed fallback code under the Browser configuration does not
participate in Native execution.

## Interface and completion criteria

- Use per-runtime handle tables with generations for long-lived cross-language
  references. Reserve IDs before publishing an operation. Retire them only
  after all readers and outstanding completions release their references.
  Persist logical objects, byte names and relationships in checkpoints.
- Rust owns generic policy and authoritative state. A driver effect identifies the
  operation and its arguments. The host resolves object identities or slots
  to driver instances, holds the buffer and returns a result or an errno.
  Pending operations keep their own references through completion. Release metadata locks before calling drivers. Revalidate parent,
  mount and address-space generations after a blocking operation.
- A mapping edit must validate all ranges and backing references before
  publication. Stop affected engines for destructive edits until page pins,
  TLB invalidation and translated-block invalidation have a tested protocol.
  A driver mapping stays pinned until every fragment and pending I/O releases it.
- Test each batch with default test parallelism and runtime-local fixtures.
  Include affinity, urgent work, shutdown, FD reuse, byte-name collisions,
  rename across mount boundaries, simultaneous faults, fork/COW, unmap during
  I/O and checkpoint round trips as the corresponding owners move.
- Run Rust tests and Clippy, the four Native .NET configurations and the
  NativeAOT guest suite on 1, 2 and 4 vCPUs. Compare only against `main`,
  using identical guest binaries and build settings in separate worktrees.
  Record wake latency, throughput, allocation and
  RSS separately. Investigate regressions before expanding admission.
- Completion requires a Native guest to schedule, resolve paths, open and
  map files, fault, fork, unmap, close and restore with all generic decisions
  in Rust. C# may retain driver objects, host integration and ABI marshalling.
  Moving a collection or individual scalar fields alone leaves the owning
  subsystem in progress.
