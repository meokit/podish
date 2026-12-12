# Emulator checkpoint/restore design

## Checkpoint contract

A snapshot records guest state at a scheduler boundary so another emulator
instance can continue executing it. The saved records exclude host GPU
handles, OS file handles, host virtual addresses, compiled blocks, threads,
delegates and async state-machine objects.

A checkpoint
must fail before publishing an image if any component cannot account for its
state; restore must fail before scheduling any guest if the image is invalid
or a required component is unsupported. An external object that has a
defined guest-visible loss protocol is an exception: restore the guest's
logical object and its loss state, not the native object. This is distinct
from silently dropping an internal object. Native headless Android 13 is
covered by the process-graph checkpoint profile described below.

The [Browser checkpoint design](browser-snapshots.md) covers the Worker
boundary, OPFS publication, Android UI and Browser acceptance plan.

## Research and semantics

- [QEMU VMState](https://www.qemu.org/docs/master/devel/migration/main.html)
  uses versioned device-local records and explicit pre-save / post-load
  hooks. Adopt the same separation between persistent values and derived
  state, but use a coordinator for cross-module references. Podish
  implements a Linux userspace kernel, so the guest process, VFS and IPC
  graphs are emulator-owned; serializing CPU and RAM alone is insufficient
  here. Start with stop-the-world checkpoints, not live migration.
- CRIU distinguishes ordinary named files (reopen and verify identity) and
  invisible files (link remap or save ghost data). See [invisible files](https://criu.org/Invisible_files)
  and [file validation](https://criu.org/Validate_files_on_restore). Linux
  [unlink(2)](https://man7.org/linux/man-pages/man2/unlink.2.html) preserves an
  open file even after its last name disappears. A saved path alone is
  insufficient: a renamed or hard-linked object can still be recoverable; a
  new file at the old path is not the old object. If the previously open
  object really cannot be recovered, retain its open description and report
  a stale/I/O error (ESTALE/EIO) on access, not an artificial EOF or EBADF.
  A new pathname lookup of an absent path still returns ENOENT. If the file
  was already unlinked at checkpoint, saving its accessible contents as a
  private ghost object can avoid loss. Never recreate a deleted host pathname
  as an implicit side effect of restore.
- Linux [mmap(2)](https://man7.org/linux/man-pages/man2/mmap.2.html) distinguishes
  an invalid/protected virtual address (SIGSEGV) from a fault on a mapped
  object that no longer provides the requested page (SIGBUS). Preserve the
  lost mapping's interval and protection, and return a bus fault on access to
  unavailable backing (SIGBUS, BUS_ADRERR, si_addr = faulting guest address;
  see [sigaction(2)](https://man7.org/linux/man-pages/man2/sigaction.2.html)).
  Do not send this fault at restore time. Restore recoverable private COW pages
  as guest data; do not let a stale shared host pointer leak through a native
  MMU. Kernel copy_from_user/copy_to_user failure remains a syscall error
  rather than an artificial guest instruction fault.
- EGL reports `EGL_CONTEXT_LOST` (0x300e). GLES reports `GL_CONTEXT_LOST`
  (0x0507) through `glGetError` and clears the error flag on read. The next
  ignored GL command on the lost context sets the flag again. Guest code can
  unbind and destroy old objects and recreate client state.
  [EGL 1.5](https://registry.khronos.org/EGL/specs/eglspec.1.5.pdf) ·
  [OpenGL ES 3.2, §§2.3.1–2.3.2](https://registry.khronos.org/OpenGL/specs/es/3.2/es_spec_3.2.withchanges.pdf#page=32)
- [Vulkan lost device](https://docs.vulkan.org/spec/latest/chapters/devsandqueues.html#devsandqueues-lost-device)
  specifies VK_ERROR_DEVICE_LOST (-4) for operations that admit runtime
  errors, bounded completion of waits, and cleanup of device child objects.
  A logical device cannot be reset into a healthy device; a newly created one
  is independent. Do not return a fake successful queue submission or leave
  an old fence waiting forever. Preserve or invalidate guest dispatch wrappers
  without reusing native handle values.

### Snapshotting blocked threads

| System | Where the blocked operation resumes |
| --- | --- |
| Linux CRIU | Stops tasks through ptrace and builds fresh tasks on restore. In the x86 register path, ordinary restart codes restore the syscall number and back up the program counter. The `ERESTART_RESTARTBLOCK` case returns `EINTR`. The kernel's timed restart path normally depends on state attached to the original task. [CRIU design](https://criu.org/Checkpoint/Restore) · [x86 implementation](https://github.com/checkpoint-restore/criu/blob/criu-dev/compel/arch/x86/src/lib/infect.c) · [Linux timed restart](https://man7.org/linux/man-pages/man2/restart_syscall.2.html) |
| gVisor Sentry | Interrupts interruptible waits and uses each syscall's restart or `EINTR` rules. For killable and uninterruptible sleeps, it saves a task run state that represents progress through the operation. The futex restart block is a concrete example of a serializable record containing the remaining relative timeout, address, expected value, and bitset. [Sentry task states](https://github.com/google/gvisor/blob/master/pkg/sentry/kernel/README.md) · [Futex implementation](https://github.com/google/gvisor/blob/master/pkg/sentry/syscalls/linux/sys_futex.go) |
| Windows S4 and QEMU | Windows restores a memory image and architectural registers, then reinitializes devices. A QEMU system snapshot includes guest RAM and CPU state plus virtual device state, including timers. A guest kernel's thread stacks and wait queues are part of that RAM. Android Studio's AVD snapshots expose this whole-device model and depend on the original emulator configuration and system image. [Windows S4](https://learn.microsoft.com/en-us/windows/win32/power/system-power-states#hibernate-state-s4) · [QEMU migration](https://www.qemu.org/docs/master/devel/migration/main.html) · [QEMU virtual timers](https://www.qemu.org/docs/master/devel/replay.html) · [Android Emulator snapshots](https://developer.android.com/studio/run/emulator-snapshots) |
| IBM AIX WPAR | The documented migration workflow freezes a workload partition and recreates its processes and state. Its device interface makes checkpoint support and required reopen operations explicit. The public interfaces describe the partition and device lifecycle. [IBM WPAR mobility](https://public.dhe.ibm.com/systems/power/community/aix/Central-VUG-Replays/Files/WPAR_Mgr_USA_User_Group.pdf#page=10) · [Driver checkpoint query](https://www.ibm.com/docs/en/aix/7.3.0?topic=w-wpar-ckpt-query-checkpoint-query-device-driver-ioctl-operation) |

#### Implications for Podish

Sentry is the closest model because Podish owns the guest scheduler and
Linux syscall state. The original scheduler checkpoint required runnable
tasks. The futex and sleep fast paths expose a point where
the scheduler owns the wait, its wake registration and its timeout.
The Android probe counted 613 waiting threads among 621 registered threads.
Later probes inventoried the wait syscalls, device ioctls and clock domains
at capture. [Scheduler gate](../Fiberish.Core/Core/KernelScheduler.Checkpoint.cs) ·
[Futex and sleep fast paths](../Fiberish.Core/Core/FiberTaskSimpleSyscallWait.cs) ·
[Android probe](#android-13-surfaceflinger)

At capture, take one scheduler boundary for tasks, wait queues, timers and
accepted completions. Give each parked operation a versioned record with
its TID, syscall and resume stage, the stable identity of its wait target,
its queue order, its signal-mask state, and its timer's clock and deadline
or remaining duration. Record an operation whose wake has already won as
completed and awaiting guest return. On restore, build the target objects
and queues first, register pending waits and reconstruct their deadlines,
then make the saved runnable tasks eligible to execute. The restore
constructs fresh host callbacks from those records.

- **Futex and sleep.** Start with private and shared futex waits and
  `nanosleep`. Capture a futex waiter's current queue key and bitset.
  Requeue can move an already admitted waiter to a different key, so
  replaying its original register arguments can wait on the wrong object.
  Shared keys must use restored backing-object identity. Reconstruct
  relative timeouts from the remaining duration and preserve the clock
  domain of absolute deadlines. Podish pauses its emulated monotonic clock
  while the image is offline. `CLOCK_BOOTTIME` and `CLOCK_BOOTTIME_ALARM`
  share that clock. Absolute `CLOCK_REALTIME` deadlines use the destination
  wall clock. [Futex requeue semantics](https://man7.org/linux/man-pages/man2/FUTEX_CMP_REQUEUE.2const.html) · [gVisor clock policy](https://gvisor.dev/docs/user_guide/checkpoint_restore/#clocks)
- **Polling.** Save each epoll registration's FD number and open-description
  identity, interest mask, user data, and one-shot state. Restore the interest
  and ready lists and preserve recorded edges while rebuilding subscriptions.
  Attach `epoll_wait` and poll waiters after their targets exist. [Linux epoll semantics](https://man7.org/linux/man-pages/man7/epoll.7.html)
- **Binder and devices.** A Binder write/read ioctl may commit commands
  before parking for replies. Capture the read-side continuation, consumed
  offsets, relevant transaction and work queues, and arena references.
  Replaying the write phase can deliver the same transaction twice. For
  waits tied to an unrecoverable host graphics object, use that object's
  defined loss completion and wake the waiter. [Android Binder write/read implementation](https://android.googlesource.com/kernel/common/+/refs/heads/android-mainline/drivers/android/binder.c#5667) · [Linux sync-file fences](https://docs.kernel.org/driver-api/sync_file.html)

Acceptance should cover an event just before and just after the capture
boundary, signal versus timeout, futex requeue before save, a shared futex
across processes, an epoll edge and one-shot rearm, and a Binder request
already sent when the caller parks. Each test should cross a fresh-runtime
restore and check the expected return, elapsed time and completion count.
A running Android device remains the integration gate for the combined
wait, Binder and graphics paths.

## Component boundaries

| Component | Snapshot state / restore strategy | Owner / implementation order |
| --- | --- | --- |
| Scheduler & safe point | Stop issuing guest slices, wait for SMP lanes to return, reconcile dirty memory, close ingress epoch; preserve runnable order, PIDs/TIDs and timer remainders. Never serialize pending CLR continuations. For v1 reject outstanding non-reconstructible waits. | Core |
| CPU | ISA tag, integer/PC/SP/flags, SIMD/FPU, TLS and architecturally visible control state. Allocate fresh engine; no callback, TLB, JIT / decoded block, native pointer. Invalidate/rebuild transient exclusive monitor and cache state as architecture permits. | Core |
| Process/thread | PID, process relations, credential/capability/limits, signal handlers/masks/queued siginfo, exit/job-control, image/heap metadata, TLS and task state. Rebuild shared namespace/address-space/file-table references rather than clone host objects. | Core |
| Memory | VMA interval, permissions, flags, offsets, backing ID, sparse resident and private modified pages, shmem object identity and shared references. Restore via fresh backing pages, COW and lazy file faults. Do not serialize native MMU metadata or external backing addresses. | Core + Hostfs |
| VFS/open descriptions | Mount identity and filesystem type, inode/dentry identity, paths/raw names, open description IDs with offsets/status, separate descriptor IDs with CLOEXEC; reopen through filesystem codecs; descriptor and mapping references must resolve to the same object. | Hostfs + Core |
| Hostfs | Validate actual host object identity; reopen without creation/truncation; recover by existing alias inside same mount if available; preserve lost-open description and lost VMA faults. | Hostfs |
| Graphics | Per-open-description logical session metadata, guest IDs/bindings, invalidated host handles; restore as lost session and report guest graphics errors. Device/shared GPU mappings that cannot be restored become lost mappings. | Graphics + Hostfs |
| Pure virtual filesystems | tmpfs/shmem content, hard links, overlay whiteouts, mount topology, writable storage generation; immutable image layers referenced by verified digest. SilkFS/persistent volume consistency must be coordinated with checkpoint. | Follow-up |
| Kernel objects & IPC | Pipes (bytes and endpoints), eventfd/timerfd, epoll interests/ready state, Unix sockets, futex waiters, SysV IPC, binder, pending restartable syscalls. Use explicit logical wait/queue codecs; unsupported types block checkpoint. | Follow-up |
| Virtual devices and host services | TTY, input devices, DRM/dma-buf/sync-file, FUSE, sound, virtual daemons, private network stack and external sockets. Guest-backed queues may be serialized; genuinely external sessions need defined loss semantics or explicit rejection. | Follow-up |
| Frontends | Container lifecycle and storage generation, device configuration, save to temp and atomically publish, resume in new container runtime; host UI connections recreated. Browser needs its own quiescence/streaming storage tests. | Follow-up |

Existing seams: [scheduler](../Fiberish.Core/Core/KernelScheduler.cs),
[task run and signals](../Fiberish.Core/Core/FiberTask.cs),
[MMU ownership](mmu-lifecycle-model.md),
[VMA](../Fiberish.Core/Memory/VMAManager.cs),
[Hostfs](../Fiberish.Core/VFS/Hostfs.cs),
[open tables](../Fiberish.Core/Syscalls/SyscallManager.FileDescriptors.cs),
[ANGLE](../Podish.Core/Graphics/AngleDevice.cs) and
[direct Vulkan](../Podish.Core/Graphics/DirectVulkanDevice.cs).

## Image and lifecycle contract

Use a versioned format with explicit primitive fields, bounded counts and
lengths, guest architecture and module versions, object IDs scoped to the
image, and explicit loss markers. Store sparse memory pages rather than
materializing every unmapped page. The reader validates all records before
publication; unsupported schemas, incomplete data, bad ranges and dangling
references must not run. Native pointers, host file descriptor numbers and
object hashes are never persistent IDs.

1. Preflight and freeze at a scheduler owner boundary; join all CPU lanes.
2. Capture a consistent object graph, reconciling native private page writes.
3. Flush checkpointable storage as required. Serialize into an unpublished
   image; errors leave the original VM runnable.
4. Construct a fresh runtime, validate image and build ID tables first.
5. Recreate guest objects and wire references. Reopen external file objects
   best effort and construct explicit lost objects where permitted.
6. Restore task registers last, rebuild fault routing and runtime caches, then
   publish/schedule restored tasks. The original VM is not needed.
7. Report how many resources were recovered/lost and eligibility failures.
   Disk filesystem state outside the snapshot may have changed; restoring a
   checkpoint is not permission to roll back arbitrary host files.

## Run, save, and restore

The native CLI supports live checkpoints on direct Hostfs and OCI
`overlay-tmpfs` roots. Supply a host path with `--checkpoint-file`.
A relative path is resolved against the CLI's host working directory.
The directory must exist.

```sh
podish run --rootfs ./rootfs --checkpoint-file ./guest.checkpoint \
  --checkpoint-after 2 -- /probe
podish run --rootfs ./rootfs --restore-checkpoint ./guest.checkpoint
```

```sh
podish run --fs-backend overlay-tmpfs --checkpoint-file ./image.checkpoint \
  --checkpoint-after 2 localhost/fixture:latest /probe
podish run --fs-backend overlay-tmpfs --restore-checkpoint ./image.checkpoint \
  localhost/fixture:latest
```

With `--checkpoint-after`, the host requests capture after the given number
of seconds. With only `--checkpoint-file`, the guest controls when capture
is requested. A privileged guest writes `1` or `1\n` to
`/sys/podish/checkpoint`.

```sh
printf 1 > /sys/podish/checkpoint
```

The control file requires guest `CAP_SYS_ADMIN`. A successful write queues
a request and yields after completing the write syscall. A successful
publication stops the source and the CLI exits with status 75. A failed
request leaves the source running and reports its cause in the CLI log.
Reading the control file reports the request status. While a request is
pending, duplicate requests return `EBUSY`. Invalid writes return
`EINVAL`. A restored control FD without a new host destination returns
`ENODEV` on a trigger. The host exclusively selects the destination path.

The writer uses a same-directory temporary file with owner-only permissions,
flushes it, publishes it without overwriting an existing file, then
synchronizes the directory before reporting success. The file contains
guest memory, so handle it as private data. Restore checks the rootfs and
compatible runtime configuration, reconstructs the guest in a new
runtime, and returns the guest's exit status. A restored guest can be
checkpointed again by combining `--restore-checkpoint` with a new
`--checkpoint-file`.

Private Android images use the version 5 envelope. It streams the graph
through Brotli and records compressed and uncompressed lengths and a
SHA-256 of the uncompressed data. The reader also accepts version 4
private Android images.

Native Wayland images use version 6 with the same compressed payload.
The header records the output dimensions, scale, compositor and graphics
launch settings. The restore uses these settings to recreate the host
display before resuming the guest.

The destination `--vcpus` sets the restored guest topology and can be
larger or smaller than the source count. It defaults to one. For more
than one vCPU, use a native build with `-p:FiberAArch64Smp=true` or
`-p:FiberI386Smp=true` for the corresponding guest architecture.
Multi-vCPU images use a version 7 header with the source vCPU count and
payload profile. Older headers imply one source vCPU. Restore validates
saved task CPU IDs against the source count.

```sh
podish run --vcpus 4 --rootfs ./rootfs --checkpoint-file ./guest-smp.checkpoint \
  --checkpoint-after 2 -- /probe
podish run --vcpus 2 --rootfs ./rootfs --restore-checkpoint ./guest-smp.checkpoint
```

The scheduler captures between rounds. It joins all vCPU workers,
commits staged memory faults, replays deferred work on the scheduler
thread and admits the deferred futex waker before running the checkpoint
callback. It checks for active execution and pending scheduler ingress
before serializing the queues. Each task keeps its accumulated CPU time
and its last virtual CPU if that CPU exists at the destination. A saved
CPU ID outside the destination topology is set to CPU 0 pending the next
dispatch. `/proc/cpuinfo`, `/proc/stat` and `sched_getaffinity` report the
destination topology.

Both runs can use independent `--cpu-opt` or `-XX:` settings supported by
their builds. Guest registers and memory are restored into fresh CPU
engines. JIT code, decoded blocks and native cache state are rebuilt as
needed. A rootfs or mount that provides `/sys/devices/system/cpu` follows
the normal filesystem restore rules. Podish does not generate that CPU
tree or rewrite its contents from the scheduler topology.

## Implemented state

| Component | State saved or reconstructed |
| --- | --- |
| Scheduler and process | The CLI saves eligible Linux tasks and process trees at a scheduler boundary. The codecs retain runnable order, supported parked waits, IDs, credentials, limits, signal state, TLS and CPU accounting. The process graph includes unreaped child exits. Restore uses a fresh scheduler. |
| CPU and address space | Versioned i386 or AArch64 register state, stack, heap, guest layout, sparse private anonymous pages, private COW pages, ELF file VMAs and their synthetic zero ranges, and signal trampolines. Restored memfd mappings share the same backing inode as the open files. |
| Mounts and paths | The CLI recreates the direct Hostfs or OCI overlay-tmpfs root, configured virtual devices, and standard mounts. Process-graph images can carry independent tmpfs and proc mounts, supported bind mounts and a writable overlay upper. Mount validation rejects changes it cannot reconstruct. The working directory is restored by path and by directory identity where supported. |
| Open descriptions | One graph shares references between FD aliases and file-backed VMAs. It preserves FD numbers, CLOEXEC, position and access flags. Console endpoints reconnect to the new runtime. Supported objects include anonymous pipes, eventfds, timerfds in the supported clock subset, signalfds, inotify on captured tmpfs and verified overlay directories, virtual netlink, and sparse memfds with seals. |
| Hostfs | Reopen the original object by identity, including a birth or generation token when available, and try surviving aliases under the mount root. If the last link was removed before capture, copy bounded readable data into a private ghost inode. A lost open description retains its FD and gives EIO on data access. A separate pathname lookup follows ordinary ENOENT semantics. |
| Lost mappings | Preserve the VMA and protection. An instruction that accesses a missing page with valid permissions receives SIGBUS and the fault address. A protection violation receives SIGSEGV. Independently saved private COW pages remain available. |
| Graphics | FD codecs preserve guest-visible loss state and logical ID high-water marks. EGL/GLES report context loss and allow cleanup and recreation. Native Vulkan returns device loss on waits and queue/device operations on old sessions. Reopening the device permits a fresh session. Driver handles and device memory contents are external to the image. |
| Wayland | The process graph preserves the daemon identity, its credentials and UTS namespace, listener, accepted Unix connection and file references. The protocol codec preserves supported object IDs, serials and xdg state. The SDL presenter can reconstruct a shared-memory window from the uploaded bytes or retain a lost GPU window's logical scene until the guest draws again. |
| Android input | An open evdev description can preserve queued input events, clock, revocation and pointer position. Capture requires released keys and buttons. A grab can be saved for a sole client. |

Restored native GPU PRIME descriptors retain their reported size and report
`POLLERR` and `EIO` for synchronization and fence operations. Reads and
writes through shared CPU mappings of those descriptors fault with
`SIGBUS`. Private native GPU mappings and Vulkan's mapped-device-memory
staging regions block capture. The image preserves the guest's Vulkan
dispatch wrappers and GLES string metadata so existing API handles can
report loss. Those old metadata mappings can survive until the guest
unmaps them or exits. Host graphics objects and GPU pixels are discarded.

Implementation entry points are
[GuestCheckpoint](../Fiberish.Core/Core/GuestCheckpoint.cs),
[FileGraphSnapshot](../Fiberish.Core/Syscalls/FileGraphSnapshot.cs),
[HostfsSnapshotCodec](../Fiberish.Core/VFS/HostfsSnapshotCodec.cs), and
[ContainerCheckpointFile](../Podish.Core/ContainerCheckpointFile.cs).

### Resident pages and dirty tracking

Each image is a sparse full snapshot. The guest checkpoint stores each
resident copy-on-write backing once across all processes and records the
virtual mappings that reference it. Restore keeps those mappings shared
until a process writes. Resident private zero pages use compact markers
and a shared read-only zero backing, including pages that mask nonzero
file contents. Unallocated anonymous pages fault in as zeroes. Clean pages
in file mappings are supplied by the restored backing file. The checkpoint
retains residency offsets for executable file pages without storing their
bytes.

Before capturing backing files, the guest checkpoint scans native dirty
bits and marks the affected shared file pages in the backing's page cache.
Regular Hostfs files write dirty pages back and synchronize the open file.
Capture fails if that writeback fails. Restored shared VMAs fault from the
verified Hostfs file. The bounded ghost mechanism still covers eligible
files unlinked before capture. Private COW changes stay in the checkpoint.
Supported tmpfs and overlay upper files save resident page contents once
per backing inode. Those in-memory files require snapshot data to restore
their contents.

On the Android 13 AArch64 Wayland hardware fixture, the original 1.5 GiB
quota was sufficient to capture and restore across host processes. The
80.5 MiB checkpoint stored 81,764 nonzero private backings, 309,833
references to them, and 7,004 zero markers. First guest memory accounting
after restore reported 412.5 MiB, compared with 1,547.3 MiB in the earlier
3 GiB diagnostic replay of the same fixture with the older format. The
older image was 453.2 MiB. These measurements report guest backing use
near scheduler start. The older format remains readable and its existing
images retain their original reconstruction cost.

## Limits

- The CLI supports native POSIX hosts and non-TTY console mode. A run
  configured with more than one vCPU needs its guest architecture's SMP
  build switch. CPU execution options must be supported by that run's
  build, and the guest instruction set is preserved across restore.
  It can save eligible process and thread trees with a common mount namespace.
  Browser, Windows, host extra mounts and
  volumes, and engine-init process trees are outside the current restore
  scope. Restore uses the same rootfs path or image and compatible graphics
  and memory configuration.
- Waits and timers outside the supported subset below, System V IPC, queued
  host continuations, unsupported socket state, named pipes, leases, active ptrace
  and unsupported mount changes are rejected. Held POSIX, OFD and flock
  locks on captured guest filesystems can be restored; blocked lockers and
  held Hostfs locks remain unsupported. The process graph supports writable
  files on captured dynamic tmpfs mounts and the OCI upper. Bootstrap
  tmpfs contents remain restricted to the eligible devtmpfs changes below.
  Shared mappings can use memfds, guest-backed DMA heap buffers, eligible
  captured tmpfs and overlay upper files, and verified read-only immutable
  layers and identity-checked regular Hostfs files. A checkpoint request
  retries brief scheduler activity for up to two seconds.
- Hostfs files outside guest memory remain external. The image never rolls
  back the host filesystem. The alias search stays within the mount root
  and is bounded. When the filesystem exposes no birth or generation
  token, device and inode identity can miss inode reuse. Hostfs directory
  and O_PATH descriptions have weaker pathname-based validation.
- Ghost copies require an open readable regular file. The limit is 16 MiB
  per file and 64 MiB per image. If copying fails or exceeds the limit,
  restoration uses stale I/O and mapping fault semantics. Storage changed
  after the source checkpoint remains the host's current storage.
- Private resident page records cover up to 256 MiB per address space.
  Captured pipe capacity is bounded to 16 MiB per pipe and 64 MiB per
  image. Detached shared-memory
  pages are bounded to 64 MiB per image. Total checkpoint file
  size is bounded to 512 MiB. The private Android envelope allows up to
  3 GiB of uncompressed payload. The reader is designed for trusted local
  images. It decodes versioned records and validates them before starting
  the new guest. Discard a fresh runtime after a failed restore.
- Process graphs can continue the captured guest monotonic epoch.
  Single-task checkpoints continue to use the destination boot clock.
  The real-time clock follows the destination wall clock.
  Native i386 TSC configuration and counter continuity remain outside the
  image. The format excludes JIT output, decoded blocks, native MMU objects,
  and host resource pointers.
- Wayland restore requires a native display and an OCI `overlay-tmpfs` root.
  The window profile covers one configured xdg toplevel and at most one
  presented surface. A shared-memory window retains its last uploaded
  pixels. A supported native GPU window stays hidden and noninteractive
  until the client submits a new frame and the host imports it. Active
  input and pending acquire, presentation feedback or uncommitted release
  requests block capture. For a single tracked GPU lease, restore can
  release the abandoned buffer on the fresh host. The pending HWC
  retirement sync-file becomes readable and reports `-EIO` in
  `SYNC_IOC_FILE_INFO`. Legacy DRM sessions with guest buffer objects
  remain outside the checkpoint scope.
  The destination must provide the configured graphics driver.
- The Android Binder graph preserves close obligations for already-delivered
  FD arrays. It uses FD slot identity and open-description identity to avoid
  closing a replacement when the recipient frees a parcel. Capture rejects
  in-flight FD transfers.

## Acceptance matrix

Each automated check must cover actual behavior after serialization and
deserialization (prefer a fresh memory/runtime instance), not just equality
of a DTO to itself. Use existing xUnit fixtures and native guest instruction
execution as available.

| Scenario | Observable requirement |
| --- | --- |
| CPU continuation, i386 and AArch64 | Saved PC/registers and guest memory drive the same instruction result after restoring in a new engine. |
| Anonymous memory | Modified resident pages and untouched sparse pages restore correctly; protection and bounds remain enforced. |
| CoW under quota | Fork with more mapping bytes than the quota, share a single restored backing per original page, and isolate writes in both processes. Resident zero pages use one backing and continue to mask private file contents. |
| Hostfs writeback | Dirty shared bytes reach the file before publication while private writes survive independently. Deleting the external backing after capture returns EIO on the saved description and SIGBUS on the shared VMA. |
| Hostfs unchanged | Reopen original object with saved access flags and offset; read remaining bytes, no retruncation. |
| Hostfs moved/replaced/removed | Recover an identifiable alias where possible; never use replacement bytes as the old open description; stale read/write fail and close succeeds; new lookup has ordinary path semantics. |
| Lost mapping | Retain mapped range; access generates synchronous SIGBUS and correct siginfo address/code; actual unmapped or disallowed accesses remain SIGSEGV. |
| GPU context/device loss | Guest EGL/GLES ioctl calls observe context loss, clean up old IDs, and render with a new ANGLE context. Guest Vulkan queue and device waits observe device loss and complete; fresh KosmicKrisp objects can execute work after cleanup. |
| Trigger and rejection | Guest control writes support immediate exit after the syscall, enforce privilege, and reject malformed commands. Unsupported capture leaves the source runnable. Truncated restore input is rejected and existing destination files are preserved. |
| Parked futex and sleep | Restore requeued futex waiters in FIFO order using their current key and bitset. A different address over the same memfd, captured tmpfs or overlay upper file still wakes a shared futex. Relative sleeps keep their remaining delay. A queued completion or unrelated timer blocks capture without consuming the event. |
| Unreaped child | The source observes a child's exit with `waitid(WNOWAIT)`. The destination's `wait4` consumes the same status once. A second wait returns `ECHILD`. |
| Guest clock and alarm | After three offline host seconds, a restored process graph continues its saved monotonic epoch. An armed absolute timerfd returns `EAGAIN` before its guest deadline and then yields one expiration. The ARM64 Android capability case exercises `CLOCK_BOOTTIME_ALARM`. |
| Proc stat | An open `/proc/<pid>/stat` resumes at its saved offset with its original open-time sample. A new open reports the restored process's current state. |
| Native Wayland | Save an idle xdg connection or a mapped shared-memory window. The same socket and object IDs work in the fresh host. For shared memory, the display presents the retained frame before the client submits another. |
| Wayland connection and graphics loss | With an open Wayland connection, verify context loss on the old EGL pbuffer and device loss on the old Vulkan queue and device. Verify rendering or submission on new objects and requests on the original Wayland connection. |
| Wayland GPU window | A public EGL client presents via Zink and the native Vulkan compositor. The old window swap reports `EGL_CONTEXT_LOST`. The client recreates the context and window surface on the original Wayland connection and presents a GPU frame in the new host. |
| Android public graphics APIs | An isolated Bionic client uses the stock EGL and Vulkan loaders with Podish Host Zink and the Direct Vulkan HAL. After fresh-host restore, old EGL swaps and Vulkan device and queue waits report loss. The client recreates its resources and executes further work. |
| Android 13 admission and live rejection | Headless ARM64 with the OCI tmpfs upper can request capture. In the diagnostic run, a rejected scheduler capture leaves the same SurfaceFlinger PID answering Binder queries and capturing a screenshot. |
| Android 13 early boot | Save init before SurfaceFlinger starts. After the saving host exits, restore the image and require Android boot completion, a live SurfaceFlinger Binder service and a visible Settings frame. |
| Android 13 after boot | Save with Settings Homepage visible. In a new host, require both original PIDs and a visible About phone activity with different app pixels at the same display size. |
| Android kernel foundations | Runnable process and thread graphs resume on both ISAs. Anonymous IPC, Unix socket pairs, shared memfd aliases and nested epoll work across fresh host processes. Kernel graph tests restore Binder handles and deliver replies to parked callers. |
| Regression | Existing VM, mappings, file operations, signal and GPU bridge tests continue to pass. |

Extending the scope to process trees or Android requires an acceptance run
with the corresponding scheduler, filesystem, IPC and device state active
across a host process restart.

### Reproduction and results

The live suite starts an actual Linux ELF, closes the source host process
after publication, and restores through a separate CLI process. The
scenarios on macOS arm64 include both i386 and AArch64, timer and guest
control triggers, immediate exit after the trigger syscall, FD offsets
and aliases, heap and COW pages, working directory and queued signals,
renamed/replaced/deleted Hostfs backing, guest SIGBUS handlers,
recheckpointed ghost files, rejection and file publication behavior.
The AArch64 cases use real headless ANGLE and KosmicKrisp and verify loss,
cleanup, and fresh context/device creation. A separate i386 smoke run
linked against glibc also resumed across a host process restart.

The CLI run passed 56 scenarios. On i386 and AArch64, it restored a futex
waiter on an OCI upper file and woke it exactly once through an independent
mapping. The AArch64 OCI run also restored a Linux probe launched with
Android Binder and an idle private network using the version 5 envelope.
The private image rejected a restore requested with host networking.
A focused .NET run passed 232
checkpoint, Binder, procfs, PTY and timer tests. The latest full suite
reported 3,057 passed, one skipped, and five SilkFS/data-volume Debug
assertion failures that also reproduce at baseline `8ef5538e`.
The focused checkpoint tests are in
[Fiberish.Tests/Snapshots](../Fiberish.Tests/Snapshots/).

```sh
. scripts/podish-env.sh
dotnet build Podish.Cli/Podish.Cli.csproj -c Debug
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Debug \
  --filter 'FullyQualifiedName~Snapshots'
python3 tests/snapshots/test_live_checkpoint.py -- \
  dotnet Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll
python3 tests/gles/test_native_egl_snapshot_loss.py
```

The live fixture requires Clang and LLD. Add `--egl` with
`PODISH_ANGLE_DIR` set to a compatible ANGLE build. To include the Vulkan
case, supply `--vulkan-driver` pointing to the KosmicKrisp framework
executable and `--vulkan-headers` pointing to the include directory.
The repository's [Apple Vulkan build instructions](host-vulkan-apple.md)
describe how to prepare this driver.

### Native Wayland

The live runner imports an AArch64 OCI image with a freestanding Wayland
client. It connects to the emulator's socket, creates xdg objects, writes
`/sys/podish/checkpoint`, and requires the saving host to exit with status
75. A second host restores the version 6 image and the client destroys its
original objects and completes a Wayland round trip on the same descriptor.
In the `mapped-shm` case it submits a blue frame, waits for
`wl_buffer.release`, and overwrites the pool with red. The restored
presenter displays its retained scene before the client draws again. The
presenter tests check that the retained pixels are the original upload.

```sh
. scripts/podish-env.sh
python3 tests/snapshots/test_wayland_checkpoint.py \
  --graphics mapped-shm --output /absolute/new-test-output -- \
  dotnet Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll
```

Use `--graphics egl` with `PODISH_ANGLE_DIR` or `--graphics vulkan`
with `--vulkan-driver` and `--vulkan-headers` to assert loss and recreation
while the Wayland connection remains open. These scenarios use an EGL
pbuffer and a Vulkan queue without a swapchain. The shared-memory scenario
exercises display restoration independently.

`--graphics egl-window` runs the public EGL window path using the native
Vulkan compositor, Host Zink and an i386 Debian rootfs with
`libwayland-dev`. Supply `--compositor`, `--egl-window-rootfs` and the
generated graphics libraries via `PODISH_GLES_GUEST_DIR`. The test requires
a GPU import and physical presentation in both host processes. The
checkpoint discards the old host texture and retains the Wayland object
IDs. The restored client sees `EGL_CONTEXT_LOST` from its old
`eglSwapBuffers` and submits a new visible frame after creating a new EGL
context and window surface. The Linux guest Vulkan bridge currently has
no Wayland WSI implementation. Its restore coverage uses direct device
and queue operations.

The [Android Vulkan native-buffer runner](../tests/vulkan/run-android-vulkan-wayland-checkpoint.py)
uses the stock Android Vulkan loader and allocator to render a triangle
into a PGR1 buffer and present through the native Wayland compositor.
The cleanup scenario releases the buffers and Wayland connection before
capture and keeps the Vulkan device live. It verifies device loss in the
new host and composes three GPU frames after creating a fresh device.
The active scenario captures with a real PGR1 attachment and pending
explicit release fence. The original Wayland connection completes a
round trip after restore. The fence polls with `POLLIN` and its status
ioctl reports `-EIO`. The old PRIME descriptor polls with `POLLERR`, and
the PRIME synchronization ioctl returns `EIO`. The old
Vulkan device returns `VK_ERROR_DEVICE_LOST`. After cleanup, a new device
and Wayland connection present a fresh native buffer. This coverage uses
Android Vulkan native buffers.
The stock Android swapchain path remains outside the verified scope.

### Android checkpoint foundations

The kernel graph API restores mixed runnable process and thread trees into
a fresh runtime. It preserves parent and child identities, inherited open
descriptions and queue ordering. Each process has its own address space
and descriptor table. Threads in the same process share its VM and table.
An already-exited child retains its waitable status, termination signal,
core-dump flag and CPU accounting without restoring a VM or descriptor
table. The restore does not generate a second exit notification.
The CLI writes a version 3 container header for ordinary process graphs and
OCI overlay checkpoints. A headless Android profile with private networking
uses version 5. Version 1 and 2 single-task checkpoints and version 4 private
Android checkpoints remain readable.

The Binder codec captures the three registered devices, manager ownership,
looper registration, arenas, live nodes and handles, reference counts, and
death registrations whose notification is still pending the peer's death.
The restore coordinator recreates arenas and their mappings before binding
descriptions to tasks. It restores delivered synchronous calls with matching
caller and receiver frames, pending node-reference acknowledgments, and
strong or weak references held by delivered buffers until `BC_FREE_BUFFER`.
For a delivered one-way message, freeing its buffer can release the next
already queued message to the same node. A process queue can retain
synchronous requests with their caller frames and supported node
notifications. Indexed nonzero handles to closed nodes remain valid handles
that return `BR_DEAD_REPLY` for a call. The codec preserves identifiable
death notifications and clear completions with their cookies and order.
Ambiguous registrations, unsupported queued messages or replies, and
allocations that own parcel FDs are rejected.

The tmpfs codec covers regular files, directories, symlinks, hard links
and explicitly supplied detached files. It preserves shared inode identity
across references. Guest-visible inode numbers can change. The overlay
codec restores a tmpfs upper and its whiteouts and opaque directories after
verifying the metadata and readable contents of its immutable lower layers.
The file graph can reopen read-only OCI lower files with verified layer and
path identity and writable overlay upper files by path and upper inode.
Independent guest-created tmpfs mounts can carry nested topology, contents
and inode identities. Supported bind mounts preserve their source
superblock and subtree aliases. The devtmpfs delta admits additions such as
socket pathname inodes and changes to mode, ownership and timestamps on
unchanged baseline objects. Removal, replacement, content and xattr
changes to those objects remain outside this scope. An empty, previously
used PTY allocator retains its next index. Live PTY pairs remain
unsupported. Shared memfd, Binder arenas and guest-backed DMA heap buffers use
the detached inode codec. DMA heap mappings keep their data after the
original descriptor closes.
Inotify watches on verified overlay directories retain their inode
identity when opened through a bind alias, including for events produced
through a different alias. A detached or replaced watch target is rejected.

The Unix-socket file graph restores stream, datagram and seqpacket peers,
pending accepts, queued data and credentials, and abstract bindings.
The file graph restores pathname bindings on captured tmpfs mounts and
the OCI root overlay upper using the exact restored inode. A Unix path
on the overlay must still name the original linked socket. A parked Unix
`accept4` can receive a connection
after restore. An untimed blocking Unix `recvfrom` with zero flags can
resume on the captured socket and report its source address using the
guest buffer length at completion. A blocking stream `recvfrom(MSG_WAITALL)`
with no source address output can restore from an initially empty receive.
Once it starts consuming fragments, capture waits for the syscall to
finish. An initially empty, untimed blocking Unix stream `read` also restores
as a parked wait and resumes using the usual stream read behavior. Its
`unix-read` wait record uses the existing parked-graph format; older readers
reject the unknown wait kind. Unsupported socket waits, renamed or
unlinked path bindings, and queued SCM_RIGHTS are rejected.

For a single AArch64 task on a direct Hostfs root, `run --android-binder`
can save and restore an eligible idle Binder context. Pass `--android-binder`
at both ends. The image records this setting and the Android identity
policy. The timer and `/sys/podish/checkpoint` triggers use the same CLI
options as the Linux profile. The AArch64 integration probe opens Binder,
registers a manager, maps an arena, saves, and verifies both the manager
and arena in a second host process. The version 2 header also reads version
1 Linux checkpoints.

The macOS arm64 CLI reopens nested epoll descriptors and connected Unix
sockets in a new host process on both guest ISAs. The epoll case checks
queued readiness, a fresh edge and a one-shot watch. The socket case checks
queued stream data, the partial-read cursor, half-close and reverse traffic.
The fork case resumes a parent and child with inherited descriptors. The
unreaped-child case verifies Linux exit and reap semantics after host exit.
The OCI case restores copied-up and newly created files, a whiteout, and live
FD offsets, and rejects a changed lower layer.
The AArch64 DMA heap case verifies two mappings of a retained buffer and a
mapping that outlived its descriptor. The exec case verifies capture after
the bootstrap process replaced its address space.

```sh
python3 tests/snapshots/test_live_checkpoint.py --arch aarch64 --case binder-idle -- \
  dotnet Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll
```

### Android 13 SurfaceFlinger

The [Android integration probe](../tests/android/SurfaceFlingerCheckpointProbe/) boots the
prepared Native ARM64 image with private networking, a temporary overlay and
guest ANGLE. It runs headless with ReDroid HWC and waits for
`sys.boot_completed=1`. It tests the runtime save and restore admission
checks, then tries the single-task and process-graph capture paths on the
running Android scheduler between guest slices. The guest records the
SurfaceFlinger PID, init status,
Binder service lookup, layer list, PNG screenshot, and logcat before and after
the attempt. The output directory also contains the runtime log, events,
and an inventory of open description types and waiting syscalls.

```sh
. scripts/podish-env.sh
dotnet run --project tests/android/SurfaceFlingerCheckpointProbe -- \
  /absolute/prepared-android-image /absolute/new-probe-output
```

On macOS arm64 with the `native-0005` fixture (layer digest
`5e58e5a42c1fa471eb8d71a71387ecaf97186285d61faab8350d9f61a90b0765`),
`android-run` rejected `--checkpoint-file` as an unknown option in the
original diagnostic. The end-to-end tests use `podish run` with the OCI
tmpfs overlay. The direct-Hostfs restore rejects a
checkpoint when the Binder option differs from the one saved in the header.

In a scheduler-boundary run, the device registered 59 processes and 620
tasks. Of those tasks, 611 were in waits, including 240 futex calls, 179
epoll calls and 126 ioctls. The descriptor inventory included 203 Unix
sockets. A later run with 57 processes and 1,006 tasks reached open
description serialization. After adding codecs for `/dev/kmsg`,
`/dev/hw_random` and the root directory, the diagnostic process graph
without a staged mount image reached `/data/misc/keystore/persistent.sqlite`.
With Settings in the foreground, a subsequent run passed mount preflight
and captured 1,659 overlay upper inodes. This run observed 61 processes
and 1,073 threads, of which 1,052 were waiting. Process-graph capture
advanced past inotify and reached an unsupported absolute timerfd.
SurfaceFlinger kept PID 83, answered Binder queries, and produced identical
540 × 320 screenshots with visible Settings content before and after the
attempt. The inventory also showed an internal ADB listener and three
active host-backed connections. A later run identified the armed alarm
as `CLOCK_BOOTTIME_ALARM`, found a parked Unix `recvmsg` and inotify
`read` in `system_server`, and encountered active guest tracing.
A subsequent capture reached an AppSearch temporary index file whose
open overlay inode differed from the current inode at the same guest path.
The OCI integration probe restores both unlinked and renamed upper files
and faults in a private page after restore. Shared aliases of a pinned old
upper keep dirty data and propagate new writes to the old inode while
the replacement remains independent.
The shared-mapping inventory also identified immutable layer and writable
overlay backing, in addition to the anonymous and tmpfs sources.

The [headless CLI acceptance runner](../tests/android/test_surfaceflinger_restore.py)
passed with the same ARM64 image. The booted guest wrote to
`/sys/podish/checkpoint` with Settings Homepage visible. The source host
published the image and exited with status 75. A separate CLI process
preserved SurfaceFlinger PID 83 and Settings PID 819, queried SurfaceFlinger
through Binder and displayed About phone. Both 540 × 960 frames were visible
and their decoded app pixels differed outside the system bars. The v5 file
was 401.9 MiB for a 1,848.2 MiB uncompressed graph. A second independent
capture and restore also passed, preserving SurfaceFlinger PID 83 and Settings
PID 825 from its own source. Both Android runs used the headless software
profile with `EnableGles=false` and no host Vulkan library configured in
the checkpoint header. A regression run after adding the Wayland codecs
also passed, preserving SurfaceFlinger PID 95 and Settings PID 826 with
complete, distinct 540 × 960 Settings frames. Separate AArch64 Linux probes verify `EGL_CONTEXT_LOST`,
`GL_CONTEXT_LOST`, and `VK_ERROR_DEVICE_LOST` and recreate graphics resources
after restore.

A separate [Bionic integration test](../tests/android/graphics-checkpoint-probe/README.md)
uses the Android public EGL and Vulkan loaders in an isolated OCI image.
It verified Host Zink on Apple M5 Max, then stopped the saving host and
started a new process. The restored client observed EGL error `0x300e`
and Vulkan result `-4` from both device and queue waits. Fresh EGL and
Vulkan resources worked after destroying the old ones. The native
Android system run also booted SurfaceFlinger on Host Zink and recorded
physical frames from its HWC Wayland connection. The early-boot hardware
test passed across host processes. After restoring init, SurfaceFlinger
reported Zink on Apple M5 Max with the Direct Vulkan HAL selected, opened
Settings and presented a GPU buffer.

The post-boot hardware test published v6 images while SurfaceFlinger was
composing through Wayland HWC. In the new host, the original SurfaceFlinger
PID 101 ran, the restored Wayland session released its old GPU attachment,
and the graphics bridge reported `EGL_CONTEXT_LOST` during image texture
binding. A repeat on the rebased branch saved a 346 MiB image after
`sys.boot_completed=1` with Settings Homepage resumed. Host Zink reported
Apple M5 Max, the direct Vulkan HAL was selected, and HWC logged physical
presentation before save. The source exited with status 75. The restored
Settings process (PID 807) received `GL_CONTEXT_LOST` from `glGetError`.
The About phone launch returned `Status: ok`. Over 300 seconds the observer
saw no resumed Settings activity and the destination compositor logged zero
new GPU imports or displayed frames. The separate Bionic and native-buffer
Wayland tests verified Vulkan device loss, creation of a fresh device, and
new GPU presentation with clients that handle the loss.

Two replays of the same post-boot image isolated a GLES error-handling bug.
The original SurfaceFlinger main thread reached `glCheckFramebufferStatus`
on a lost context and then repeatedly read `GL_CONTEXT_LOST` without any
intervening GL work. The original Settings render thread showed the same
error-read loop. Android 13's GLES RenderEngine drains GL errors until
`GL_NO_ERROR` and returns the framebuffer failure to the composition engine.
[AOSP GLESRenderEngine, Android 13 r83](https://android.googlesource.com/platform/frameworks/native/+/refs/tags/android-13.0.0_r83/libs/renderengine/gl/GLESRenderEngine.cpp#1015)

With the corrected error flag, the same SurfaceFlinger thread read
`GL_CONTEXT_LOST` followed by `GL_NO_ERROR` and proceeded to subsequent
composition attempts. It continued to fail framebuffer binding on the
restored context. The lifecycle trace recorded cleanup of old images and
no destruction or creation of an EGL context by SurfaceFlinger. Android's
RenderEngine logged the composition abort and Podish HWC logged that the
client target was not submitted as a dma-buf. The new host still logged
zero displayed frames over the 150-second replay. Settings retried
`eglMakeCurrent` with its old context. Its RenderThread logged a fatal
`EGL_CONTEXT_LOST` and terminated with `SIGABRT`. The same-process recovery
check still requires rebuilding the guest graphics resources.
[AOSP EglManager, Android 13 r83](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/libs/hwui/renderthread/EglManager.cpp#532)

In a separate diagnostic run, the restored guest requested
`setprop ctl.restart surfaceflinger`. Android init stopped the restored
SurfaceFlinger, restarted zygote, and started a new SurfaceFlinger process
with PID 1970. The destination compositor displayed a new 540 × 960 GPU
frame about 43 seconds after init accepted the request. The Android launcher
became the resumed activity and the compositor continued to display GPU
frames. The 240-second diagnostic window ended without a resumed About phone
activity. This path restarts Android graphics and application processes.

Another diagnostic image removed only the zygote restart hook from the
SurfaceFlinger init service. After a post-boot restore, the replacement
SurfaceFlinger PID was visible in 3.0 seconds and its Binder service in
4.2 seconds, timed from init accepting the restart. During the Settings
relaunch, system_server crashed and zygote exited 14.9 seconds after the
request. The first physically displayed GPU frame came at 46.6 seconds,
and About phone resumed at 52.5 seconds, both after zygote restarted.
These timings establish service availability and desktop recovery after
a cascading restart. The AOSP zygote signal handler exits when its
system_server child dies.
[AOSP zygote, Android 13 r83](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/core/jni/com_android_internal_os_Zygote.cpp#458)

A second run with the same service override observed the display without
starting an activity after restore. The replacement SurfaceFlinger PID
appeared at 2.7 seconds and the Binder service answered at 3.7 seconds.
The original zygote PID was still running at the last guest check, 83.3
seconds after the request. The host recorded no new GPU import or
physical presentation through the end of the 85-second observation.

#### Binder and fence controls

The same Android image was run continuously and after restoration into
a fresh host, with the zygote restart hook removed in both cases. In each
run a Bionic client registered a death recipient on SurfaceFlinger before
the restart. In the restore cases the registration was already present at
capture. The same client observed one death callback, received
`STATUS_DEAD_OBJECT` from the old Binder object, and successfully pinged
the replacement from the service manager. A fresh GLES/Vulkan client
could create resources and submit work inside the full guest.

| Case | Result after the restart |
| --- | --- |
| Continuous guest, restart SurfaceFlinger | New Binder service responded. Zygote stayed up. The host displayed no new GPU frame. |
| Restored guest, restart SurfaceFlinger | The pre-capture death recipient fired and the replacement service responded. Zygote stayed up. The host displayed no new GPU frame. |
| Restored guest, restart Composer and SurfaceFlinger | Both guest service PIDs changed and the old Wayland connection closed. The replacement Binder service responded. Zygote stayed up. The host displayed no new GPU frame. |

The fence investigation found a Linux ABI discrepancy. The virtual
`sync_file` previously returned `POLLERR` for an errored fence, which
Android's `sync_wait` treated as an invalid descriptor. Linux reports a
terminal fence through `POLLIN` and exposes a negative terminal status
through `SYNC_IOC_FILE_INFO`. The active Vulkan Wayland test verifies both
operations after restore and displays a frame with a newly allocated
buffer. Replaying the full-system images with only this fence correction
left the Android desktop without a new frame in both restart cases.
[Android common kernel sync_file](https://android.googlesource.com/kernel/common/+/refs/heads/android13-5.15/drivers/dma-buf/sync_file.c#204) ·
[AOSP libsync](https://android.googlesource.com/platform/system/core/+/refs/tags/android-13.0.0_r83/libsync/sync.c#136)

A second continuous-versus-restored comparison requested Android's
`bootanim` service after the SurfaceFlinger restart and then relaunched
Settings after a force-stop. Boot animation exited normally in under
one second in both runs. The zygote PID remained unchanged, About phone
did not resume, and the host displayed no GPU frames. These tests
exercise Binder death delivery, replacement lookup and fresh offscreen
rendering.

#### Cause of the black screen after a SurfaceFlinger-only restart

With zygote left running, the new SurfaceFlinger reported the powered-on
physical display in both the continuous and restored guests. WindowManager
still retained the old display's window state. In both runs, a Settings
launch failed in `WindowContainer.setInitialSurfaceControlProperties` with
`Surface.OutOfResourcesException: DEAD_OBJECT` from
`SurfaceControl.nativeCreate`. A separate Java client carried a
`SurfaceSession` across the checkpoint. That same process could create a
layer before the compositor restart. After the restart, the preserved
session returned `DEAD_OBJECT` and a newly constructed session immediately
created the same layer. The system service lookup can reconnect while a
per-session `ISurfaceComposerClient` remains bound to the previous
SurfaceFlinger process. WindowManager's `DisplayContent` keeps a
`SurfaceSession` and uses it when building child layers. These transactions
still target the old compositor after service lookup starts finding the
replacement.
[AOSP SurfaceComposerClient, Android 13 r83](https://android.googlesource.com/platform/frameworks/native/+/refs/tags/android-13.0.0_r83/libs/gui/SurfaceComposerClient.cpp#2109) ·
[AOSP DisplayContent, Android 13 r83](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/services/core/java/com/android/server/wm/DisplayContent.java#5221)

A fresh client created a synthetic color layer on the already powered
display. Reapplying power and the display projection produced no frame.
On another restore, the same color-layer probe produced two GPU imports
immediately after an explicit `BOOT_FINISHED` transaction with the zygote
PID unchanged. Neither import received a positive physical presentation
receipt in that run. The Settings launch still failed at window-layer
creation. SurfaceFlinger guards composition while in `BOOTLOADER`; a
first latched buffer or boot completion lets it leave that state.
[AOSP SurfaceFlinger, Android 13 r83](https://android.googlesource.com/platform/frameworks/native/+/refs/tags/android-13.0.0_r83/services/surfaceflinger/SurfaceFlinger.cpp#2182)

A separate restore used a fresh BLAST queue and Hardware Canvas without
sending `BOOT_FINISHED`. The first 540 × 960 buffer reached the host over
the restored HWC Wayland connection 0.22 seconds after the producer
posted it. The host drew the surface and returned discarded physical
presentation feedback.

A follow-up restore left the zygote restart hook disabled, restarted
SurfaceFlinger, sent `BOOT_FINISHED`, and ran an independent fullscreen
Hardware Canvas producer that posted alternating colors through a fresh
BLAST queue. The first physical frame was confirmed 13.8 seconds after
init accepted the restart. The host confirmed 81 presented frames over
the run and zygote kept PID 145. Starting Settings still failed with
`DEAD_OBJECT`. A fresh producer can use the replacement compositor while
the surviving WindowManager retains the old connection and layer tree.
This test recovers the independent producer's visible output. The
original Android desktop and window state remain unavailable.

In another hardware restore, both guest samples reported the original
SurfaceFlinger, zygote and `system_server` PIDs 101, 145 and 227. The
original SurfaceFlinger accepted a
synthetic primary-display hotplug (`1037`) and a forced composite (`1004`).
It still reported `GL_CONTEXT_LOST`, and the host recorded no new GPU buffer
import or physical presentation during the 130-second observation. A
fresh Hardware Canvas producer posted its first buffer to this process.
The display hotplug path reallocates display state and framebuffers.
The RenderEngine is created in `SurfaceFlinger::init` and survives the
hotplug, including its lost graphics context.
[AOSP SurfaceFlinger, Android 13 r83](https://android.googlesource.com/platform/frameworks/native/+/refs/tags/android-13.0.0_r83/services/surfaceflinger/SurfaceFlinger.cpp#6086)

The Android 13 patch for `ro.hardware.egl=podish_host` keeps the existing
RenderEngine interface and remembers surface texture names across context
loss. After `GL_CONTEXT_LOST`, the next draw recreates the GLES backend and
maps those names to textures in the new context. Existing `ExternalTexture`
references continue to point to the same interface. This preserves the
compositor Binder objects used by WindowManager. A one-shot request also
reconnects the primary physical display through SurfaceFlinger's existing
hotplug path to replace the lost client targets. This changes the display
sequence while keeping its existing Binder token. The patch targets the
non-threaded GLES configuration on the primary display. Application
buffers still need valid backing. Applications must recreate graphics
resources or be relaunched individually if they exit on context loss.
[Android RenderEngine patch](../android/patches/frameworks/native/0001-podish-recover-gles-context.patch) ·
[Podish HWC](../android/hwc/hwcomposer.c#L202)

The first rebuild-only version was compiled on `jiang-workstation` and
tested with Host Zink and the direct Vulkan HAL. The original
SurfaceFlinger PID 101 received `GL_CONTEXT_LOST` and recreated its
RenderEngine. Old client targets continued to fail framebuffer binding.
Injecting one primary reconnect let the host physically present new
hardware frames with SurfaceFlinger, zygote and `system_server` still at
PIDs 101, 145 and 227. ActivityManager briefly reported About phone
resumed after relaunching Settings. The host did not show a finished
Settings page. A later `SIGABRT` terminated `system_server` and Android
restarted zygote. The capture used a diagnostic CLI size limit and the
replay used a header-only copy with 3 GiB of memory, since restoring under
the original 1.5 GiB quota ran out of memory before Android resumed.

The automatic reconnect version was also built on `jiang-workstation` as
an AArch64 Android 13 `surfaceflinger`. In a post-boot restore with a 3 GiB
diagnostic quota, the original SurfaceFlinger reconnected the primary
display and recreated the GLES backend without a test-issued hotplug.
The host confirmed a new physical frame about 18 seconds after the new
CLI started. The test first redrew a fresh Hardware Canvas layer, then
force-stopped only Settings and opened About phone. The destination host
window showed the complete page. Three navigation icons still appeared as
black squares. The Settings process was relaunched, while SurfaceFlinger,
zygote and `system_server` retained PIDs 101, 145 and 227 across the
107-second observation. The host confirmed 208 physical presentations.
The patch must be present in the guest image before capture. The final
checkpoint was 453 MiB. A separate replay of the original file with the
stock CLI and the original 1.5 GiB quota still failed while restoring
private pages, before SurfaceFlinger could run. The diagnostic copy
differed only in the stored memory quota.

The 1.5 GiB quota applies to live guest backing pages. A running zygote
and its forked children can share one copy-on-write backing page. The
older capture format recorded the contents separately for each private
virtual mapping and then compressed the payload in the host. Its restore
allocated a separately charged COW page for each private record and
eagerly mapped previously resident executable file pages. That snapshot
contained 371,893 private page records
(1,452.7 MiB at 4 KiB each), leaving 83.3 MiB under the original quota.
The first memory accounting after the process graph was restored in the
3 GiB run reported 1,547.3 MiB in use, including 94.6 MiB in file cache
and readahead classes. The original quota failed during graph construction.
The allocation classes include demanded file pages. Identical payloads
across processes do not establish which pages shared a physical backing.
An earlier checkpoint from the same Android profile contained 405,788
private records. Those records alone required 1,585.1 MiB on restore.
The restore command validates that the configured quota matches the
checkpoint header.
[Fork backing](../Fiberish.Core/Memory/OwnerPageSlots.cs#L290) ·
[Capture and restore](../Fiberish.Core/Core/EngineSnapshot.cs#L143) ·
[COW allocation](../Fiberish.Core/Memory/VMAManager.cs#L3715) ·
[Configuration validation](../Podish.Core/ContainerCheckpointFile.cs#L128)

The navigation icon artifact also appears in a cold boot with unmodified
SurfaceFlinger and no checkpoint. Android 13 SystemUI rasterizes its button
drawables into bitmaps and caches hardware copies when drawing on a hardware
Canvas. A standalone hardware Canvas probe drew an `ARGB_8888` bitmap and
its hardware copy side by side, with and without the SystemUI tint.
The original retained its transparent corners. The hardware copy rendered
as an opaque black square in both rows. Reading it back showed
`0xff000000` at both the formerly transparent corner and the colored center.
The Host GL trace recorded a successful writable EGLImage publication
and a subsequent external reader import with no corresponding refresh of
the reader texture for the probe bitmap. Tracing the original SystemUI
draws showed the same sequence for the 42×46 navigation bitmaps. Skia
declares a default precision for `samplerExternalOES`. The shader
rewriter expects that token in a uniform declaration and declines to
rewrite the shader when it encounters the precision declaration. No
external sampler is registered for that program, so the draw skips
refreshing the reader texture from the published backing.
[AOSP KeyButtonDrawable, Android 13 r83](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/packages/SystemUI/src/com/android/systemui/navigationbar/buttons/KeyButtonDrawable.java#329) ·
[Podish shader rewriter](../Podish.Core/Graphics/ExternalImageShader.cs#L67) ·
[Podish external image reader](../Podish.Core/Graphics/AngleDevice.LinearReader.cs#L440)

The Host GL shader rewriter now retains the external sampler's declared
precision when rewriting each unqualified uniform. Explicit qualifiers
and the ordinary `sampler2D` default remain intact. Android with stock
SurfaceFlinger showed all three navigation icons at cold boot and the
hardware bitmap probe read the original transparent corner and red
center. The 1.5 GiB restore used the rebuilt SurfaceFlinger and the same
shader rewriter. It showed the first fresh physical frame about 16 seconds
after launch. Settings was restarted individually and About phone
displayed the navigation icons. SurfaceFlinger, zygote and
`system_server` kept PIDs 101, 145 and 231 throughout the 101-second
observation.

The first physical frame is timed from the host CLI's image-start log.
In the 16.4-second replay, the guest scheduler started at 5.1 seconds.
The display probe requested composition and SurfaceFlinger reported
`GL_CONTEXT_LOST` at 11.1 seconds. It finished rebuilding RenderEngine
at 12.9 seconds. The probe powered on the display at 15.3 seconds and
Wayland confirmed a new GPU buffer at 16.4 seconds. This scenario used a
diagnostic display transaction and power-on. A replay without the probe
ran the guest and switched to Quickstep through HOME. Throughout that
observation, the host window showed its background while ActivityManager
reported the Launcher activity as resumed. A second no-probe checkpoint
presented its first GPU frame at 31.3 seconds, before the test requested
HOME. A repeat of the probe-assisted replay presented at 14.8 seconds
before the probe's power call, so first-frame timing varies with the
composition activity.
An instrumented replay of the same Settings checkpoint spent 1.5 seconds
reading, decoding and verifying the checkpoint, 0.5 seconds restoring the
overlay upper, and 1.6 seconds restoring the process graph. The guest
scheduler started 5.3 seconds after the CLI's image-start log.

Launcher may exit after restoring its lost graphics session. In the
16.4-second run, the saved Quickstep process (PID 871, identified by its
APK mapping) terminated with SIGABRT after the first physical frame. In
the no-probe run, Quickstep PID 851 received `GL_CONTEXT_LOST`, exited,
and ActivityManager started PID 2903. The thread that received the GL
error terminated with SIGABRT. ActivityManager's exit record left the
native abort reason unknown. In the second no-probe run, the original
Launcher PID 861 stayed alive in the background for the first 30 seconds.
Requesting HOME caused its render thread to report `GL_CONTEXT_LOST` and
terminate with SIGABRT. The next process, PID 2889, showed the Launcher
desktop while SurfaceFlinger retained PID 101.

Two guest recovery experiment sets separated physical presentation from
desktop readiness. With one shared 1.5 GiB checkpoint, passive resume
and a forced SurfaceFlinger composite had no new physical frame in
their 13-second tests. Relaunching Launcher alone also left the host
background visible. Combining the forced composite and Launcher
relaunch presented a black GPU frame at 14.3 seconds. A positive
presentation receipt can therefore arrive while the desktop is unusable.
With a second checkpoint, reapplying display projection and requesting
fresh composition could produce frames or bring back Launcher content.
In the short observation windows, all five variants sampled
`mCurrentFocus=null` after requesting HOME. These runs did not establish a
repeatable interactive recovery. The exit criterion must include a visible
Launcher window, window focus, and a displayed response to input.

An isolated diagnostic build extended the scheduler's `PodishBootProfile`
to report every 500 ms during restore. It sampled the guest PC on slice
boundaries at intervals of at least 10 ms, associated it with an ELF
mapping, and reported the wait syscall, process and thread IDs.
Across the 20 full windows before the probe-assisted first frame,
10.38 of 10.54 seconds were spent inside scheduler dispatch slices.
The diagnostic `app_process` alone accounted for about 2.77 seconds of
slice wall time, including samples in the Android linker and LZ4.
SurfaceFlinger had threads waiting in `epoll_pwait`, `futex` and
`ioctl` across those windows. The sampler reports wall time in the
dispatch path and observes PCs at slice boundaries.

A follow-up replay used one 88.6 MiB hardware checkpoint and a 1.5 GiB
guest quota. The observer reapplied display projection, powered on the
display, and submitted changing content to request composition. It then
force-stopped the saved Launcher process and started HOME explicitly.
Two fresh host processes physically presented a GPU buffer at 10.2 and
12.7 seconds. WindowManager first reported a focused Launcher window at
28.0 and 30.5 seconds, about nine seconds after `am start -W` reported
success in each run. In both runs, an Android `input swipe` opened the
application drawer on the host window. The new Launcher PID remained
the same across the swipe and SurfaceFlinger kept its saved PID.

Restarting Settings first and then sending the HOME key to the saved
Launcher briefly produced a focused Launcher window at 24.5 seconds.
The saved Launcher received `EGL_CONTEXT_LOST`, ActivityManager started
a replacement, and the host showed the wallpaper at the post-input
sample. With Settings first and an explicit Launcher force-stop, the
HOME key left Settings focused at the end of the focus polling window.
The original SystemUI also exited after EGL errors in the direct HOME
runs. Its replacement had not drawn both system bars by the time the
Launcher was interactive. The two direct runs validate the Android
input-injection path and visible Launcher response. Native host pointer
delivery and automatic recovery of the saved foreground app still need
verification in this scenario.

A second 91.9 MiB checkpoint at the same quota tested whether display
recovery and HOME startup could overlap. The serial control obtained
Launcher focus at 28.7 seconds and still showed the desktop after the
swipe. Two overlapping replays obtained Launcher focus at 28.0 and 27.6
seconds. Their post-input screenshots at 34.9 and 33.8 seconds showed the
application drawer. The overlapping runs sent HOME about five seconds
earlier, but their first physical GPU frames arrived about three seconds
later. In one overlapping run the observer also tried to locate SystemUI
before HOME and found no PID. The event log showed that ActivityManager
restarted SystemUI on its own, so the run measures overlap alone. A
focused window is an intermediate milestone. The screenshot after input
is the check for a visible response.

A third 92.3 MiB checkpoint compared package force-stop with sending
`SIGKILL` to only the saved Launcher PID. Each replay ran the display
probe first and then explicitly started HOME. Force-stop produced a
focused Launcher at 26.7 seconds and the screenshot showed the drawer
at the 33.2-second sample. Terminating only the process took 28.3 and
35.1 seconds at the same milestones. Both replays logged a Launcher
pause timeout and kept SurfaceFlinger alive. The app drawer remained
visible in the final samples at 39.4 and 41.5 seconds. Those screenshots
also showed the SystemUI status clock after ActivityManager restarted
SystemUI. The observer sampled the navigation bar in `DRAW_PENDING`
earlier in both runs, and these cases did not exercise its controls.

The existing Android 13 HWUI RenderThread teardown path can release its
Skia context and notify pipelines to destroy their EGL surfaces.
Recovering an app in place also requires detecting loss at its EGL entry
points, recreating the context and surfaces, and scheduling a complete
redraw. The hardware trials above use the stock HWUI lifecycle.
[AOSP RenderThread, Android 13 r83](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/libs/hwui/renderthread/RenderThread.cpp#310)

#### Choosing a checkpoint during startup

For a reusable desktop checkpoint, the timing tests use the first host
CLI image-start message as time zero. They record the first confirmed GPU
presentation, WindowManager focus on the actual Quickstep Launcher window,
and whether a guest input produces a visible result on the host. Settings
`FallbackHome` is a separate window. It can still have focus after
`sys.boot_completed=1` on this image.

The 1.5 GiB hardware fixture reached Launcher focus at 90.5 seconds on
cold boot. Capturing after `boot_progress_pms_ready` produced a 30.5 MiB
checkpoint and reached Launcher focus at 69.1 seconds in a new host.
The first physical GPU frame came at 40.5 seconds. Both tests showed the
Launcher desktop. The post-swipe screenshots still showed the desktop,
so these two figures measure desktop focus and presentation. The first
PackageManager capture attempt encountered an active Binder message and
the retry published the image. SurfaceFlinger was already running at
capture and the restored session reported `GL_CONTEXT_LOST` during
the remainder of boot.
[AOSP PackageManagerService, Android 13 r83](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/services/core/java/com/android/server/pm/PackageManagerService.java#2136)

The `boot_progress_ams_ready` event precedes the initial HOME launch.
Capturing on that event produced a 40.5 MiB checkpoint. The new host
physically presented a GPU buffer at 24.0 seconds and reached Launcher
focus at 49.9 seconds. The following screenshot showed the desktop at
55.3 seconds. Both intermediate checkpoints used a diagnostic display
transaction after restore. They still passed through the startup
`FallbackHome` window before Quickstep took focus.
[AOSP ActivityManagerService, Android 13 r83](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/services/core/java/com/android/server/am/ActivityManagerService.java#8146)

The first-focused-Launcher test waited for Android to report boot
completion and the boot animation to stop. It then waited two seconds
after Quickstep obtained window focus and requested capture with HOME
still in front. The 80.2 MiB checkpoint presented a new GPU buffer at
9.5 seconds in the destination. After the diagnostic display transaction
and a Launcher relaunch, the desktop regained window focus at 34.4
seconds. The 39.2-second screenshot showed the drawer after a swipe and
an immersive-mode prompt over the top of the drawer. The test used no
foreground Settings activity.

The pre-Launcher checkpoint waited for boot completion and user 0's
credential-encrypted storage, while `FallbackHome` still held focus. An
initial capture failed with an outstanding NTP socket. An independent
capture at the same milestone published a 67.7 MiB checkpoint. Replaying
it without the diagnostic display transaction had no new displayed GPU
frame or Launcher focus through 27.5 seconds. Replaying with the display
transaction produced a physical GPU frame at 11.2 seconds and still had
no Launcher focus at 29.9 seconds. Both runs issued an explicit HOME
request during observation.

The first-focused-Launcher checkpoint restored Launcher content over
the host compositor's blue backdrop. The cold-boot and earlier startup
checkpoint screenshots showed the guest wallpaper, status clock and
navigation buttons. The pre-Launcher replay without the display probe
showed the same blue backdrop while the compositor reported zero drawn
guest surfaces. A complete desktop check includes the guest wallpaper
and system bars as well as the Launcher and its response to input.

A longer desktop replay reproduced the missing wallpaper and bars and
captured their recovery without switching away from HOME. The 84.6 MiB
source recorded `HAS_DRAWN` for `ImageWallpaper`, `StatusBar` and
`NavigationBar0` before capture. The old SystemUI process reported
`GL_CONTEXT_LOST` after restore and ActivityManager restarted it.
Quickstep regained focus at 31.3 seconds, with the host backdrop still
visible. The wallpaper service connection was null in this interval.
The 43.4-second screenshot showed the Android wallpaper and both bars.
The following WindowManager dump reported `HAS_DRAWN` for all three
windows and WallpaperManager again reported a live service connection.
[AOSP ImageWallpaper, Android 13 r83](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/packages/SystemUI/src/com/android/systemui/wallpapers/ImageWallpaper.java#231)

One replay of those same checkpoint bytes terminated the saved SystemUI
process at 5.3 seconds. ActivityManager started the replacement.
Quickstep regained focus at 27.3 seconds, again over the host backdrop.
The 39.5-second screenshot showed the Android wallpaper, status bar and
navigation buttons, and the following WindowManager dump confirmed each
surface had drawn. The force-stop of Launcher and the display transaction
were the same in the two replays. Each SystemUI strategy was measured
once. For this fixture, capture after the actual Launcher has focus and
the three desktop surfaces have drawn. Measure restore readiness after
they are visible again and the Launcher can respond to input.

#### Native AArch64 SMP comparison

A native macOS arm64 CLI built with `-p:FiberAArch64Smp=true` and the
default interpreter cold-booted the same hardware Android image at a
1.5 GiB guest quota with each `--vcpus` setting. A static AArch64 guest
probe verified affinity masks `0x1`, `0x3` and `0xf`. These timings are
one run per setting on the same binary and start at the CLI's image-start
message.

| Guest vCPUs | First physical GPU frame | Boot completed | Launcher focus |
| ---: | ---: | ---: | ---: |
| 1 | 53.3 s | 100.8 s | 119.8 s |
| 2 | 44.0 s | 56.7 s | 73.8 s |
| 4 | 39.9 s | 51.2 s | 67.2 s |

The one- and four-vCPU screenshots confirmed that a guest swipe opened
the application drawer. The two-vCPU run showed the Launcher desktop
after the swipe. At the time of these cold-boot comparisons, the former
one-vCPU checkpoint guard rejected four-vCPU capture and restore
requests with status 125. The SMP build with
`--vcpus 1` restored the existing 84.6 MiB desktop checkpoint. With the
same diagnostic display transaction and Launcher relaunch, Quickstep
regained focus at 29.7 seconds. The 42.0-second screenshot showed the
wallpaper, status bar and navigation buttons, and the following window
dump confirmed that all three surfaces had drawn.
[AArch64 SMP build and runtime options](aarch64-guests.md#aarch64-smp)

#### Native AArch64 JIT comparison

The SMP CLI was rebuilt with `-p:AArch64Jit=ON`. The cold runs used the
same binary, hardware Android fixture and 1.5 GiB quota with
`-XX:JitMode=off` or `-XX:JitMode=exact`. Each table entry is one run,
timed from the CLI's image-start message with JIT tracing disabled.

| Guest vCPUs | JIT mode | First physical GPU frame | Boot completed | Launcher focus |
| ---: | --- | ---: | ---: | ---: |
| 1 | Off | 52.1 s | 63.0 s | 82.5 s |
| 1 | Exact | 45.1 s | 52.2 s | 67.0 s |
| 4 | Off | 39.8 s | 51.4 s | 70.2 s |
| 4 | Exact | 40.6 s | 47.4 s | 64.5 s |

In a separate four-vCPU Exact run, the compiler trace recorded
installation during a shared-memory slice. Two host thread samples
contained 52 and 58 distinct addresses in executable blocks recorded by
that trace, confirming guest execution of generated code. Launcher
gained focus at 64.4 seconds in the traced run.
[Native JIT build and runtime options](build-presets.md#native-jit-host-matrix)

#### Multi-vCPU checkpoint acceptance

The native Linux test exercises both host-timer and guest control-file
capture. Three workers update counters in a shared memfd while a fourth
child is parked on a shared futex. It checks that all workers resume, the
waiter wakes once, and the aggregate matches the sum of the worker
counters. The restore also checks `getcpu`, `sched_getaffinity` and
`/proc/cpuinfo` against the destination topology.

The hostfs fixture changes `/sys/devices/system/cpu/online` in place and
adds or removes CPU directories between host runs. The old `online`
descriptor retains its offset and reads the updated backing file. A
fresh lookup of a removed entry returns `ENOENT`, while reads through
its former descriptor return `EIO` if the backing cannot be reopened.
A fresh lookup can open a newly added CPU entry.

```sh
python3 tests/snapshots/test_live_checkpoint.py --arch aarch64 \
  --case smp-guest-trigger --case smp-host-timer --case smp-shrink --case smp-grow \
  -- dotnet /path/to/Podish.Cli.dll
```

With the native JIT built for the guest instruction set, add
`--case smp-jit-to-interpreter --case smp-interpreter-to-jit` to
exercise independent execution settings on the two hosts.

The AArch64 run passed the four topology cases and both JIT switch
directions. The i386 run passed the four topology cases using workers
in one address space and also checked the destination topology through
CPUID. A four-vCPU i386 checkpoint also resumed at one vCPU in a build
without SMP. On i386, restore prefaults eligible executable pages into the
canonical pooled file cache when the destination uses SMP. This keeps
restored code eligible for dispatch on worker CPUs when the engine is
attached to a task.

On macOS arm64, a 1.5 GiB Android 13 guest with four vCPUs, Host Zink
and Wayland saved a 96.0 MiB version 7 checkpoint after Android had
booted and drawn the desktop. The source exited with status 75. A
separate host with the same vCPU count confirmed a fresh GPU frame
11.5 seconds after launch and Launcher window focus at 30.2 seconds.
The test used the diagnostic display transaction and a Launcher
relaunch. SystemUI restarted twice in this run. The 66.8-second capture
showed the Android wallpaper, status bar and navigation controls.

A second independent four-vCPU hardware capture produced a 98.8 MiB
image. After restoring in a new host, the desktop screenshot at 64.0
seconds showed all three desktop surfaces. A guest tap on the Gallery
icon moved WindowManager focus to Gallery at 70.1 seconds and the
destination displayed its album screen. This verifies Android input
injection in the restored instance.

The two-vCPU early-boot hardware test restored Android init from a
version 7 image into a separate host. SurfaceFlinger started, reported
the host Zink renderer and direct Vulkan HAL, and the host confirmed a
new GPU frame. Settings reached the foreground. The separate early-boot
software headless check reached a live Settings activity and
SurfaceFlinger service at two vCPUs, with a black guest screenshot at
its first visual assertion. The repeat waited for Settings to take
window focus and report `HAS_DRAWN`. The first screenshot command failed
and the retry captured a visible 540 × 960 Settings frame. A two-vCPU
headless cold boot also produced a black screenshot after the same
window checks. A single-vCPU headless restore passed the visual check.
The same SMP-enabled binary restored an existing v6 Android checkpoint
at one vCPU and reached Launcher focus on the host window.

Cross-topology hardware validation used two Android 13 snapshots. An
early-boot image saved at one vCPU with JIT off resumed at four vCPUs
with native Exact JIT. The guest reported four processors, and
SurfaceFlinger with host Zink and the direct Vulkan HAL presented a new
frame with Settings in the foreground. An existing 98.8 MiB post-boot
image saved at four vCPUs resumed at two vCPUs with Exact JIT. The first
host GPU frame arrived at 9.0 seconds, Launcher took focus at 28.0
seconds, and a 59.7-second screenshot showed the wallpaper and system
bars. Guest touch input opened Gallery at 65.0 seconds. The desktop
fixture used the same diagnostic display transaction and Launcher
relaunch as the equal-topology hardware run. The native JIT trace
recorded generated code installed in shared-memory slices in both
destination runs.

A separate software-rendered Android fixture restored its visible UI
through Wayland while preserving zygote PID 145, `system_server` PID 230,
SurfaceFlinger PID 101, and Settings PID 832. The source saved a 314 MiB
checkpoint with Settings Homepage visible. The destination drew the saved
surface after 5.8 seconds, received new `wl_shm` commits and confirmed a
physically presented new frame after 15.8 seconds. It then resumed the
About phone activity in the same Settings process. Screenshots of the
source and destination host windows showed the two distinct pages.

This test used an isolated HWC prototype. It keeps the current `wl_shm`
buffer alive after `wl_buffer.release` until a replacement is committed, and
omits explicit synchronization on the software-only surface. With the
stock HWC, capture rejected the destroyed current buffer. Retaining the
buffer alone advanced capture to the check that rejects synchronized SHM
buffers. The prototype was built into the test image before capture. It
does not convert existing hardware-rendered snapshots.

To reproduce the post-boot run on macOS arm64, use the prepared native
Android image with the Podish Wayland HWC, host GLES adapter, and direct
Vulkan HAL. Set the four paths in the command to that OCI image directory
and the three host framework executables. The observer waits for Android
boot completion and a resumed Settings Homepage before requesting the
checkpoint. After restarting the host process, it looks for the original
SurfaceFlinger and Settings PIDs, a new Settings activity and a physically
presented GPU frame.

```sh
. scripts/podish-env.sh
PODISH_HOST_GL_BACKEND=zink \
PODISH_HOST_ZINK_LIBRARY="$zink" \
PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY="$kosmickrisp" \
python3 tests/android/test_surfaceflinger_restore.py \
  --image "$android_image" --output artifacts/android-postboot-hardware \
  --compositor "$compositor" --vulkan-driver "$kosmickrisp" \
  --active-graphics-only --timeout 300 -- \
  dotnet Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll
```

The Android 13 HWUI swap path treats EGL errors outside its invalid-surface
cases as fatal. The emulator delivers context loss through the public
driver API. The effect on a stock app or SurfaceFlinger depends on its
graphics lifecycle and requires the system-level acceptance run.
[Android 13 HWUI source](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-13.0.0_r1/libs/hwui/renderthread/EglManager.cpp#L558-L572)

The real Android capture runs covered named shared futexes, Binder death
acknowledgements and closed owners, timer cleanup, pending private TCP
connects, and the OCI upper pathname binding for the zygote socket. Two
uncompressed runs reached publication and exceeded the 512 MiB file limit.
The compressed envelope let the same profile publish within that limit.

The early-boot scenario passed on the same ARM64 fixture. A host timer
captured Android init to a 1.1 MiB image, and the source host exited
with status 75. A new CLI process restored init, reached
`sys.boot_completed=1`, queried SurfaceFlinger PID 83 through Binder,
verified Settings PID 826 through ActivityManager, and captured a 540 × 960
portrait frame showing Settings Homepage and its visible controls. The
test waits for the Settings activity and its compositor layer.
SurfaceFlinger starts after the checkpoint in this scenario.
The v5 CLI also restored the existing v4 early-boot image to a visible
Settings Homepage.

### Supported parked waits

The single-task API and the process graph can restore an ordinary private
futex or a shared futex backed by a captured memfd or DMA heap buffer.
The process graph also accepts exactly identified files in captured tmpfs
mounts and the OCI overlay upper. Restore checks that original file aliases
resolve to one inode and distinct identities remain distinct. The key
includes the file page index and the futex word's offset within that page.
The codecs accept
`FUTEX_WAIT` with or without a relative timeout and untimed
`FUTEX_WAIT_BITSET`. The wait record uses the current key after requeue and
preserves the queue order and bitset. Restore reattaches admitted waits
without repeating the syscall's comparison against guest memory.

Relative sleeps on `CLOCK_MONOTONIC` retain the remaining time and the
guest remainder pointer used for signal interruption. Restored timers
start from the time the destination rearms them. The image's offline time
does not count against the remaining timeout. The saved scheduler
ordering is used when waits and timerfds rearm.

Epoll restores the watch graph, readiness, nested watches, and admitted
parked waits. Timed waits retain their remaining time. A temporary signal
mask is restored on readiness or timeout, and the original mask is written
to the signal frame on interruption. Poll and ppoll retain descriptor
aliases and reconstruct event registrations. Signalfd watches keep their
task context, and parked signal waits preserve signal selection and masks.
Admitted anonymous pipe reads preserve waiter order, interruption, and the
normal read result, including partial copy and EOF.
Parked direct inotify reads preserve queued events and their delivery
order. A buffer too small for the first event still returns `EINVAL`
and leaves the event queued. Admitted Unix and netlink `recvmsg` waits
retain the guest address and buffer descriptors sampled on syscall
entry. Receive queues with unsupported mixed registrations are rejected.
Binder can restore reads including the
read phase of an ioctl whose writes were already consumed. It resumes
the read on a message or signal without replaying commands.

Armed timerfds preserve their unread expiration count, interval,
remaining delay, and order alongside parked-wait timers. The delay is
frozen while the image is offline for relative timers and for absolute
`CLOCK_MONOTONIC`, `CLOCK_BOOTTIME` and `CLOCK_BOOTTIME_ALARM` timerfds
saved in a process graph. The emulator uses the same guest epoch for
these clocks and has no separate guest suspend clock. Absolute real-time
timerfds and armed cancel-on-clock-set timers remain unsupported.

Absolute `CLOCK_REALTIME` futex and clock-nanosleep waits retain their wall
clock deadline, so offline time counts toward expiration. Process-graph
images preserve absolute `CLOCK_MONOTONIC` futex and clock-nanosleep
deadlines on the continued guest clock. PI futex waits, unrelated timers,
and other unsupported kernel or host waits remain outside this subset.
If a completion is being delivered at capture, the attempt can retry
after the syscall result settles. Parked-wait images without seccomp use
version 2 of the kernel snapshot record. Runnable-only version 1 images
remain readable.

The live CLI test checkpoints a running nanosleep and a timed futex wait on
both i386 and AArch64, then verifies success or `ETIMEDOUT` after starting
a new host process. The scheduler integration tests also cover requeue
order, memfd aliases in separate processes, a queued completion racing
capture, and rejection of a sleep record with no timer.

Seccomp-bearing kernel checkpoints use image version 3 (runnable) or 4
(parked), so older readers reject them instead of ignoring sandbox state. The
image stores a shared, ordered filter graph and identity-capability baseline
references. Restore verifies every cBPF program and rejects invalid references
or filter chains before guest execution. The base versions for images
without filters are 1 and 2. Images with additional mount or file-lock
state use distinct versions so earlier readers reject them.

A non-bootstrap thread group may be checkpointed after its leader exits if
at least one sibling remains and all surviving threads share the captured
address space and descriptor table. Its process record stores a surviving
representative TID separately from the original PID; no leader is synthesized.
These records add 131072 to the process-graph version so earlier readers reject
them. A bootstrap process without a live leader remains unsupported.

An admitted headless Android private network restores supported host-backed
streams and datagrams with explicit loss semantics. A restored TCP stream
reports readiness, EOF, `EPIPE` and a one-shot `SO_ERROR` of `ECONNRESET`.
A captured nonblocking host connection attempt also ends with one reset.
Its guest local port remains reserved and `getpeername` reports `ENOTCONN`.
Capture rejects unsupported blocking connect waits and settled host errors.
A restored connected UDP socket reports the error and can use its normal
send path for new datagrams. Host buffers and in-flight traffic are outside
recovery scope. The native witness rejects unmatched ports, unsupported
socket or wait state, and pending native packets.

A separate isolated private NAT process graph restores the guest control
plane and a fresh internal TCP listener, including FIFO parked `accept4`
calls. The native namespace must prove that the listener has no pending
handshakes, accepted peers or buffered packets. This test uses a namespace
owned by the test, without published ports or outside producers.
