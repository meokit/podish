# Independent data volumes: Native Alpine slice

This is an opt-in generic Engine storage path; it does not modify the default
image overlay behavior or claim Android storage compatibility.

## Try it

Use a prepared indexed Alpine OCI store whose layer tree includes existing
directories for `/dev`, `/proc`, `/data`, `/run`, and `/tmp`. For the
standard ephemeral network configuration binds, also include regular files
`/etc/hosts`, `/etc/hostname`, and `/etc/resolv.conf` in the image. An ordinary
Alpine minirootfs may need these mountpoints added *before* importing it.

```sh
# Use the built CLI and an absolute independent store path.
cli=/path/to/Podish.Cli.dll
image=/path/to/prepared-alpine-oci-store
volume=/path/to/silk-data-volume

dotnet "$cli" run --rm --fs-backend layerfs \
  --data-volume "$volume:/data" --tmpfs /tmp --tmpfs /run \
  "$image" /bin/sh -c 'echo hello > /data/hello; touch /tmp/session-only'

dotnet "$cli" run --rm --fs-backend layerfs \
  --data-volume "$volume:/data" --tmpfs /tmp --tmpfs /run \
  "$image" /bin/sh -c 'cat /data/hello; test ! -e /tmp/session-only; ! touch /etc/forbidden'

dotnet "$cli" volume export "$volume" --output /path/outside-volume/data.tar.gz
```

`--fs-backend layerfs` mounts the merged prepared TAR index as the read-only root,
with no writable root overlay. No guest root mutation is necessary to mount an
existing directory. This backend requires the prepared index and doesn't repair
or rewrite stored image metadata. `--tmpfs` and `--data-volume` require existing
canonical directory targets; no implicit directory creation or symlink traversal.
`--data-volume` selects a separate SilkFS store outside the container session tree.
The volume path is serialized with the launch spec; `--rm` removes the session,
not its data. The store has an exclusive cooperative filesystem lock held until
runtime teardown. A second session and stopped-volume export both fail while
that lease is held.

A Native host share can still be explicitly mounted at a separate prepared
mountpoint, e.g. `--volume /host/share:/mnt/share`. It is not included in the
data volume archive. The usual generated network-config binds are also
separate ephemeral mounts.

## Generic host adapter contract

For embedders, a `PodishRunSpec.FileSystemMounts` entry is
`new ContainerFileSystemMount(GuestPath, Source, Func<KernelRuntime, SuperBlock>, ReadOnly)`.
Factories are in-process launch-time adapters (JSON ignored) and receive the
active runtime context. No native volume path is sent to a Browser adapter.
Returning a layerfs root from an external root filesystem factory selects
read-only mount flags. `TmpfsMounts` and native `DataVolume` persist in CLI run
metadata. Existing generic filesystem backends remain available.

## Full data-volume archive

`volume export` takes the lease on a stopped SilkFS data store, traverses its
superblock (not the guest's live mount namespace) and writes a PAX tar or
gzip-compressed tar. Files are read through a bounded stream, not retained in
one in-memory byte array. The archive includes inode directory entries,
numeric uid/gid/mode, mtime/atime/ctime, hardlinks, symlinks, FIFO and device node
metadata, and binary extended attributes via the libarchive PAX extension.
Existing output is never overwritten; completed output is published only
after writing finishes. The temporary output is owner-readable/writable
on Unix.

Limitations: current exporter rejects sockets and filenames or link targets
that cannot be represented as UTF-8 PAX names; sparse file logical bytes
are exported but sparse hole topology is not preserved. Restore/import,
encrypted archives, a stable Android device catalog, device-specific
quota/statfs and Android FUSE are separate work. SilkFS's native backing has
not acquired a new quota in this slice; do not infer a valid logical quota
from the old synthetic statfs numbers.

## Verified on arm64 macOS, .NET 12 preview

With the Alpine 3.22.0 AArch64 prepared OCI fixture, two separate live
`--rm` sessions demonstrated:

- root mount reported `layerfs ro,relatime`; arbitrary write under `/etc` failed
  with EROFS; `/data` reported a writable SilkFS mount;
- new file, modes, ownership, hardlink and symlink survived restart; tmpfs
  marker did not; explicit hostfs sharing worked;
- a standalone native ARM64 POSIX guest probe completed its write and read
  phases (random/sparse I/O, mmap/msync, fcntl locks, xattrs, fsync, EXDEV,
  truncate and open-unlink behavior);
- a second CLI process could neither mount the same data volume nor export
  it while the first session held its lease; export succeeded after exit;
- external tar reader verified file contents, uid/gid/mode, hardlink and
  symlink identities.

The focused `DataVolumeMountTests` suite passed 11/11 cases including
mountpoint validity, concurrent lease rejection and PAX binary-xattr export.
No Android runtime or full POSIX conformance suite was run.
