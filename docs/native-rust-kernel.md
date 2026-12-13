# Native Rust kernel

Native builds of Fiberish.Core and Fiberish.Tests select `FIBER_NATIVE_KERNEL`.
[The kernel crate](../Fiberish.Kernel/src/lib.rs) uses Rust std with no third-party
dependencies. [Fiberish.Netstack](../Fiberish.Netstack/Cargo.toml) links it into
the existing Native cdylib and staticlib so NativeAOT links one Rust runtime and
allocator. All kernel exports use the `fk_` prefix. Rebuild the Rust artifact
and the managed assembly together. A pre-migration netstack binary lacks those
symbols. Wasm32 excludes the Cargo dependency. Browser keeps the managed paths.

## Ownership

| Rust module | Native state and operations | C# responsibilities |
| --- | --- | --- |
| [registry](../Fiberish.Kernel/src/registry.rs) | PID/TID allocation, membership, recycled slots and checkpoint high water mark | Root array, scheduler admission, process tree and reaping |
| [task](../Fiberish.Kernel/src/task.rs) | Process, thread identity and status, credential tuples, ID transitions, limits, generation-checked wake arbitration and AArch64 identity reads | Group lists, capability and Android policy, exec and clone orchestration, continuations |
| [scheduler](../Fiberish.Kernel/src/scheduler.rs) | Priority donation closure, aging, ordering and affinity assignment | Ready queue, thread context, CPU execution and joins |
| [timer](../Fiberish.Kernel/src/timer.rs) | Hierarchical wheel, expiration, cancellation and deadline queries | Clock, callback lifetime and execution |
| [signal](../Fiberish.Kernel/src/signal.rs) | Dispositions, pending queues, masks, delivery and signalfd selection | Guest frames, ptrace, signal delivery and task wake |
| [futex](../Fiberish.Kernel/src/futex.rs) | Private/shared keyed buckets, ticket registration and cancellation, masked wake, two-key operations and completion FIFOs | Guest memory access, PI owner coordination, timers, delivery of wake callbacks |
| [vma](../Fiberish.Kernel/src/vma.rs) | Shared range endpoints, ordered index, overlap windows and free region selection | File bindings, splitting and merging, page faults, backing pages, COW and JIT invalidation |
| [dac](../Fiberish.Kernel/src/dac.rs) | Creation mode, DAC lookup, chmod/chown and sticky directory checks | Inode attributes, supplementary group membership and path resolution |
| [fd](../Fiberish.Kernel/src/fd.rs) | FD allocation, reservations, duplication, replacement, CLOEXEC, fork and range close | File description lifetime, Binder slot identity, final close and driver calls |
| [file_lock](../Fiberish.Kernel/src/file_lock.rs) | POSIX and OFD range conflicts, split/merge and flock | Owner references, cross-inode wait graph and wake callbacks |
| [pipe](../Fiberish.Kernel/src/pipe.rs) | Ring storage, atomic writes, packets, splice and readiness | Endpoint lifecycle, Guest buffer transfers, wait registration |
| [epoll](../Fiberish.Kernel/src/epoll.rs) | Interest masks, edges, one-shot state and ready queue rotation | Driver polling, listener subscriptions and wait dispatch |
| [event](../Fiberish.Kernel/src/event.rs) | eventfd counters, timerfd expiration and readiness | Clock conversion, timer registration and notifications |

The C++ CPU/JIT and C# devices, drivers, Binder implementation, concrete
filesystems, Linux syscall decoding and scheduler loop retain their roles.
The Native public collection types for pending signals, signal actions and
resource limits changed. Host code should use the snapshot/restore methods,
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
- A worker enters through the existing guarded AArch64 syscall dispatcher.
  Identity reads 172–178 run in Rust after the existing ABI and seccomp checks.
  The worker can register private untimed futex waits and claim matching
  waiters. Blocking the Guest task, resuming it, PI ownership and mapping
  mutations still require the scheduler.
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
the epoch, including an empty wake. A failed probe or changed epoch defers the
original syscall for a fresh comparison on the owner. No guest memory access
or managed callback runs under a Rust lock.

Only private WAIT, WAIT_BITSET, WAKE and WAKE_BITSET enter this path, with
no timeout, tracing, pending unmasked signal or seccomp filter. A matched
wait or successful wake ends the lane's slice. After all lanes join, the
owner publishes new waiter roots, delivers claimed tickets in bucket order,
then arms any remaining waits through the ordinary async syscall path.
A wake can therefore win in the same round as registration. Cancellation
cannot reclaim a removed ticket. Checkpoints see only settled queue ordinals.

Timed and shared waits, mixed-ISA execution, PI, requeue, and WAKE_OP retain
owner dispatch. Guest CPUs are quiescent across CMP_REQUEUE comparisons or
WAKE_OP word updates and the Rust queue transaction. PI priority donation
and owner transfer retain their existing semantics. WAIT_REQUEUE_PI and
CMP_REQUEUE_PI still use the existing simplified requeue behavior.

## Reproduction

Use the SDK in global.json and the [native build prerequisites](build-presets.md).
The guest runner uses Zig to build static AArch64 musl ELFs in a temporary rootfs.

```sh
cargo test --locked --release --manifest-path Fiberish.Kernel/Cargo.toml
cargo clippy --manifest-path Fiberish.Kernel/Cargo.toml --all-targets -- -D warnings
dotnet test Fiberish.Tests -c Release
dotnet test Fiberish.Tests -p:AArch64Jit=ON
dotnet test Fiberish.Tests -c Release -p:AArch64Jit=ON -p:FiberI386Smp=true
dotnet publish Podish.Cli -c Release -r osx-arm64 -p:AArch64Jit=ON -p:PublishAot=true -m:1
cli=Podish.Cli/bin/aarch64-smp/Release/net12.0/osx-arm64/publish/Podish.Cli
python3 tests/aarch64/native-kernel.py "$cli" --vcpus 1
python3 tests/aarch64/native-kernel.py "$cli" --vcpus 4
```

The runner also accepts a managed Podish.Cli.dll. The first guest exercises
thread identity, signal delivery, pipe duplication, epoll, eventfd, timerfd,
mprotect, fork, COW, wait and resource limit isolation in one process tree.
The second guest checks masked waits, CMP_REQUEUE, WAKE_OP and cross-process
shared mapping identity after fork. Six stress cases then cover futex,
first-touch faults, FD operations and clocks.
