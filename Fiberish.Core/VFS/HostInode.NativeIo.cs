#if FIBER_NATIVE_KERNEL
using Fiberish.Core;
using Fiberish.Native;
using Microsoft.Win32.SafeHandles;

namespace Fiberish.VFS;

public partial class HostSuperBlock
{
    private NativeHostIoTransport? _transport;
    private HostIoQueue? _nativeIo;

    internal HostIoQueue NativeIo
    {
        get
        {
            lock (Lock)
                return _nativeIo ??= new HostIoQueue(_transport = new NativeHostIoTransport());
        }
    }

    private void ShutdownNativeIo()
    {
        HostIoQueue? queue;
        NativeHostIoTransport? transport;
        lock (Lock)
        {
            queue = _nativeIo;
            transport = _transport;
            _nativeIo = null;
            _transport = null;
        }
        queue?.Dispose();
        transport?.Dispose();
    }
}

public partial class HostInode
{
    // A queued operation outlives the descriptor slot and may outlive the
    // syscall itself. The transport releases the lease on physical completion.
    internal sealed class HostHandleLease : IDisposable
    {
        private readonly HostInode _inode;
        private readonly SharedHostFileState? _shared;
        private readonly bool _writable;
        private SafeFileHandle? _handle;

        internal HostHandleLease(HostInode inode, LinuxFile file, bool writable)
        {
            _inode = inode;
            _writable = writable;
            _shared = GetOpenState(file)?.SharedState;
            if (_shared != null)
            {
                _shared.AcquireLease(writable);
                return;
            }
            var handle = GetOpenHandleFromFile(file) ?? throw new IOException("Missing open host file handle.");
            var held = false;
            handle.DangerousAddRef(ref held);
            _handle = handle;
        }

        // Windows opens transient handles. Open on the worker and verify the
        // resulting identity before touching a potentially replaced pathname.
        internal SafeFileHandle Handle
        {
            get
            {
                if (_handle != null) return _handle;
                var access = _writable ? FileAccess.ReadWrite : FileAccess.Read;
                var opened = File.OpenHandle(_shared!.CurrentPath, FileMode.Open, access, HostFileShare);
                try
                {
                    if (!HostInodeIdentityResolver.TryResolveOpenHandle(opened, out var identity) ||
                        identity != _inode.Identity)
                        throw new IOException("Host file identity changed before queued I/O.");
                    return _handle = opened;
                }
                catch
                {
                    opened.Dispose();
                    throw;
                }
            }
        }

        public void Dispose()
        {
            if (_shared == null)
                _handle!.DangerousRelease();
            else
            {
                _handle?.Dispose();
                _shared.ReleaseLease(_writable);
                _inode.ReleaseSharedFileState(true);
            }
        }
    }

    internal HostHandleLease? HoldOpenHandle(LinuxFile? file, bool writable = false)
    {
        if (file == null || GetOpenState(file) == null && GetOpenHandleFromFile(file) == null)
            return null;
        return new HostHandleLease(this, file, writable);
    }

    // Keep mapped pages authoritative. A cold read uses a private buffer so
    // no guest translation, span or mapping lease survives a scheduler wait.
    protected override bool UseAsyncVectorRead(FiberTask task) => CanQueueIo(task);

    // Internal, unbound callers have no running event loop to deliver replies.
    internal bool CanQueueIo(FiberTask? task) => Type == InodeType.File &&
        task?.CommonKernel.OwnerThreadId == Environment.CurrentManagedThreadId;

    public override async ValueTask<int> ReadToHostAsync(FiberTask? task, LinuxFile? file, Memory<byte> buffer,
        long offset, bool noWait = false)
    {
        if (task == null || file == null || !UseAsyncVectorRead(task))
            return ReadWithPageCache(file, buffer.Span, offset);
        if (offset < 0) return -(int)Errno.EINVAL;

        const int pageSize = LinuxConstants.PageSize;
        var total = 0;
        byte[]? scratch = null;
        while (total < buffer.Length)
        {
            var index = offset / pageSize;
            var length = Math.Min(buffer.Length - total, pageSize - (int)(offset % pageSize));
            int count;
            if (index <= uint.MaxValue && HasResidentMappingPage((uint)index))
            {
                count = ReadWithPageCache(file, buffer.Span.Slice(total, length), offset);
            }
            else
            {
                if (noWait) return PartialIoResult(total, -(int)Errno.EAGAIN);
                var version = MappingReadVersion;
                scratch ??= new byte[Math.Min(buffer.Length, pageSize)];
                count = await QueueColdReadAsync(task, file, scratch.AsMemory(0, length), offset);
                if (count < 0) return PartialIoResult(total, count);
                if (file.IsClosed || IsFinalized) return PartialIoResult(total, -(int)Errno.EBADF);
                if (version != MappingReadVersion ||
                    index <= uint.MaxValue && HasResidentMappingPage((uint)index)) continue;
                // Do not install a detached copy in the host-mapped cache.
                // Subsequent mmap stores must keep aliasing the host file.
                scratch.AsSpan(0, count).CopyTo(buffer.Span[total..]);
            }
            if (count < 0) return PartialIoResult(total, count);
            total += count;
            if (count < length) break;
            offset += count;
        }
        return total;
    }

    private ValueTask<int> QueueColdReadAsync(FiberTask task, LinuxFile file, Memory<byte> bytes, long offset)
    {
        var queue = ((HostSuperBlock)SuperBlock).NativeIo;
        HostHandleLease? lease;
        try { lease = HoldOpenHandle(file); }
        catch (Exception ex) { return ValueTask.FromResult(MapHostException(ex)); }
        if (lease == null) return ValueTask.FromResult(-(int)Errno.EBADF);
        return queue.ExecuteAsync(task, HostIoOperation.Read, (long)Ino, offset, default, bytes,
            nativeOperation: (request, buffer) =>
            {
                try { return RandomAccess.Read(lease.Handle, buffer, request.Offset); }
                catch (Exception ex) { return MapHostException(ex); }
            }, nativeLease: lease);
    }

    // Unix mmap holds a duplicate of the original host descriptor. Windows
    // opens transient handles and can change backing between read and map.
    public override bool SupportsAsyncMappingRead => Type == InodeType.File && !OperatingSystem.IsWindows() &&
        SuperBlock.MemoryContext.HostMemoryMapGeometry.SupportsMappedFileBackend;

    public override ValueTask<int> ReadMappingPageAsync(FiberTask task, LinuxFile mappingFile,
        Memory<byte> buffer, long offset, bool noWait = false)
    {
        if (noWait) return ValueTask.FromResult(-(int)Errno.EAGAIN);
        if (mappingFile.IsPathOnly || (mappingFile.Flags & FileFlags.O_WRONLY) != 0)
            return ValueTask.FromResult(-(int)Errno.EBADF);
        if (!CanQueueIo(task))
            return ValueTask.FromResult(BackendRead(mappingFile, buffer.Span, offset));
        return QueueColdReadAsync(task, mappingFile, buffer, offset);
    }

    internal override bool PublishReadMappingPage(LinuxFile mappingFile, uint pageIndex, long offset,
        ReadOnlySpan<byte> contents)
    {
        // The worker pread warms the host page cache. The MM owner has
        // revalidated the VMA, backing inode, generation and byte count.
        // Bind the live file so a concurrent or future write remains visible.
        if (HasResidentMappingPage(pageIndex)) return true;
        var mapping = EnsureMapping();
        var page = TryCreateHostMappedMappingPage(mappingFile, pageIndex, offset, writable: false);
        return page != null && RegisterAndInstallMappingPage(mapping, pageIndex, page) != IntPtr.Zero;
    }

    private ValueTask<int> QueueDurableFlushAsync(FiberTask task, LinuxFile? file)
    {
        var queue = ((HostSuperBlock)SuperBlock).NativeIo;
        HostHandleLease? lease;
        try { lease = HoldOpenHandle(file, writable: true); }
        catch (Exception ex) { return ValueTask.FromResult(MapHostException(ex)); }
        if (lease == null) return ValueTask.FromResult(-(int)Errno.EBADF);

        return queue.ExecuteAsync(task, HostIoOperation.Flush, (long)Ino, 0, default, default,
            nativeOperation: (_, _) =>
            {
                try
                {
                    var handle = lease.Handle;
                    if (!FlushMappedWindowsToBacking()) return -(int)Errno.EIO;
                    FlushHandleToDiskInternal(handle);
                    return 0;
                }
                catch (Exception ex) { return MapHostException(ex); }
            }, nativeLease: lease);
    }
}
#endif
