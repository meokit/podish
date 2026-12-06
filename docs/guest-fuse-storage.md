# Guest Linux FUSE storage (implementation boundary)

This is an engine filesystem, not an Android storage-policy adapter. A real guest
userspace daemon communicates with the guest kernel via `/dev/fuse`; the
filesystem can be mounted over an ordinary guest directory. Persistent data is
the backing filesystem's responsibility, not FUSE's (e.g. a daemon accesses
independently mounted persistentfs at `/data/fuse-backing`). Host and Browser
access restrictions remain the responsibility of their normal filesystem
backends and device APIs.

## Data path

```
guest client (open/read/write/stat/rename/...)
  -> SyscallManager / VFS -> FuseInode (protocol NodeId, daemon fh)
  -> FuseConnection request queue
  -> guest daemon read/readv on /dev/fuse
  -> daemon (e.g. libfuse3 -> /data/fuse-backing)
  -> guest daemon write/writev on /dev/fuse
  -> response unique -> cooperative scheduler wakes client
```

No host FUSE kernel, virtual success-only mount, synchronous host thread waiting
on guest code, or nested scheduler is used. The existing pathname walker is
synchronous; supported syscall handlers run a bounded, per-attempt memoized
LOOKUP/READLINK/GETATTR path resolution scope. Only these read-only queries can
defer and re-enter pathname resolution. Remote mutations and handle I/O issue
explicit asynchronous requests rather than retrying a syscall after mutation.
The request scope is intentionally limited to the audited syscall set; adding
new handlers requires checking that all deferred queries occur before side
effects. The mount/daemon run on the same cooperative scheduler; a true
multi-scheduler/SMP-safe connection needs further validation and synchronization.

## Wire/ABI matrix

| Surface | Implementation |
|---|---|
| `/dev/fuse`, INIT | character device major 10 minor 229; packet header/unique/length/error validation, bounded queues and 128 KiB I/O; protocol 7.31 with negotiated write size; atomic truncation and big writes advertised |
| mount | legacy `mount("fuse", ...)` and `fuse.<subtype>`, fd/rootmode/user_id/group_id/default_permissions/allow_other; guest CAP_SYS_ADMIN; NODEV/NOSUID preserved across remounts |
| readiness / daemon descriptors | read/write/readv/writev, nonblocking read, poll/epoll registrations; FUSE_DEV_IOC_CLONE shares connection, last independent open description close disconnects |
| traversal | LOOKUP, GETATTR, READLINK; cross-syscall revalidation rather than daemon timeout caching; wire NodeId distinct from exported st_ino |
| regular files | OPEN, CREATE, READ, WRITE, FLUSH on explicit descriptor close, RELEASE, FSYNC; handle-based stat and resize |
| mappings | Scheduler-aware cold read, private COW and read-only shared mappings with retained daemon file handle; clean local mapped pages invalidated by forwarded data changes; writable shared mapping rejected explicitly |
| directory | OPENDIR, READDIR into getdents64, MKDIR, RMDIR, RELEASEDIR, FSYNCDIR |
| namespace | UNLINK, LINK, SYMLINK, RENAME, RENAME2 (noreplace/exchange if supported by daemon), MKNOD for regular files only |
| metadata | SETATTR for truncate/chmod/chown/timestamps; SET/GET/LIST/REMOVEXATTR; fresh attributes on lookup/stat; STATFS delegated rather than fabricated capacity |
| lifecycle | FORGET for duplicate lookups and evicted cached inodes; pending requests wake ENOTCONN on destruction/disconnection; live device read returns ENODEV; normal nonbusy unmount detaches mount and closes connection on last superblock release |
| permissions | mount-owner gate unless allow_other, existing guest VFS DAC and sticky-bit checks, mount read-only restrictions; request header contains FSUID/FSGID/TGID. Default permissions are always checked conservatively, not bypassed. |

## Deliberately incomplete Linux features

This is not a claim of exhaustive Linux FUSE compatibility. The following are
not implemented or not proven by the above:

- Read-only shared and private mappings work for the tested local data changes.
  Writable MAP_SHARED returns EOPNOTSUPP, and daemon-originated mapped page
  invalidation is not implemented. See [the async mapping writeback boundary](async-file-mapping.md).
- Cache invalidation notifications, READDIRPLUS, splice, automatic writeback,
  directory notifications, read/write cache hints and all FUSE protocol
  extension capabilities are not negotiated. No daemon poll notification
  opcode support for files within a mount (device readiness itself is separate).
- FUSE advisory locking/ioctl/passthrough, direct I/O flags, INTERRUPT requests,
  fallocate, copy_file_range, lseek extension, fuseblk and CUSE are not complete.
- Special node creation and open-time FIFO/socket/special-device semantics,
  new mount API FUSE creation (`fsopen`), generalized execution and arbitrary
  path-walking syscall support are not complete. Daemon must support forwarded
  operations; daemon-defined `ENOSYS` is not success unless Linux requires it.
- A signal can interrupt an outstanding request; the daemon may already have
  executed the mutation. It is not replayed. Asynchronous descriptor
  retirement sends RELEASE, but explicit close FLUSH is not issued on every
  implicit process-exit/dup2/close-range path.
- Queue saturation can return EAGAIN; cleanup enqueue under saturation can
  retain remote references until a later lookup or disconnection. A fully
  throttled queue and BATCH_FORGET are follow-up work.
- Normal session disconnect is implemented. Explicit FUSE_DESTROY wire
  request, full lazy-unmount lifetime, multi-scheduler/SMP consistency and
  remote inode/generation reclamation under sustained pressure need additional
  validation. A daemon's destroy callback alone is not proof of a DESTROY packet.
- Existing VFS path aliases, permission semantics (including ACL/SELinux
  enforcement), exact nanosecond timestamps/blocks accounting and advanced
  Linux open/mount flag semantics require separate conformance work. No Android
  scoped-storage or SELinux policy bypass is intended.

## Validation and profiling

The Alpine ARM64 guest fixture uses actual libfuse3 3.16.2; it manipulates a
persistentfs-backed directory from guest userspace, not a host passthrough FUSE
daemon. The integrated v7 fixture passed twelve phases on both Native and Browser,
including shared read mapping, private COW after closing the original fd,
permissions, local advisory locks, persistent remount and daemon disconnect.
A separate seven-phase device/MT suite passed on both platforms, including
four overlapping real libfuse callbacks. INIT reported protocol 7.31,
max_write 131072. See [integration results](storage-fuse-stress-integration.md)
and [device/MT evidence](fuse-device-readiness-multithread.md). Android was
not booted.

Set host environment variable `PODISH_FUSE_PROFILE=1` before CLI launch to
emit per-connection `FUSE_PROFILE` lines on disconnect. They report queued
requests, matched replies, returned errors, mean queue-to-reply round-trip
in microseconds, and peak pending/queued counts. They contain no file data,
pathnames, IDs or ownership metadata. FORGET does not expect a reply. A request
interrupted before a reply or aborted by disconnect is reflected in the
difference between submitted and matched replies; the mean only covers matched
wire replies. Profiling is opt-in and excludes guest daemon backing work not
represented by a wire request.
