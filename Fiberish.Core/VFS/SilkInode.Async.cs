using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.SilkFS;

namespace Fiberish.VFS;

public sealed partial class SilkInode
{
    private const int PayloadError = -(int)Errno.EIO;
    private ISilkAsyncPayloadStore? AsyncStore => SilkSb.AsyncReader as ISilkAsyncPayloadStore;
    internal bool UsesAsyncPayload => Type == InodeType.File && AsyncStore != null;

    // A logical edit can involve several queue requests and a final SQLite
    // publication. Keep the inode reserved, never a monitor or session, across
    // waits. Task teardown also drops the reservation and any quota charge.
    private int _editing;
    private bool _contended;
    private sealed class Edit(SilkInode inode, KernelScheduler scheduler) : IDisposable
    {
        internal long Reserved;
        public void Dispose()
        {
            if (Reserved != 0) inode.SilkSb.Payload.Account((ulong)Reserved, 0);
            Volatile.Write(ref inode._editing, 0);
            if (!inode._contended) return;
            inode._contended = false;
            BrowserSchedulerHostBridge.WakeHostIoWaiters(scheduler);
        }
    }

    private async ValueTask<IDisposable?> BeginEdit(FiberTask task, Edit edit)
    {
        while (Interlocked.CompareExchange(ref _editing, 1, 0) != 0)
        {
            _contended = true;
            if (await new BrowserSchedulerHostBridge.HostIoWait(task, -1) == WakeReason.Signal)
                return null;
        }
        return BrowserSchedulerHostBridge.TrackHostIoRequest(task, edit);
    }

    internal ValueTask<int> OpenPayloadAsync(FiberTask task, LinuxFile file)
    {
        if (_inlineData != null) return ValueTask.FromResult(0);
        return AsyncStore!.OpenAsync(task, (long)Ino, PayloadOpenMode(file));
    }

    private async ValueTask<int> WriteAll(FiberTask task, ReadOnlyMemory<byte> data, long offset)
    {
        while (!data.IsEmpty)
        {
            var n = await AsyncStore!.WriteAsync(task, (long)Ino, offset, data);
            if (n < 0) return n;
            if (n == 0 || n > data.Length) return PayloadError;
            data = data[n..];
            offset += n;
        }
        return 0;
    }

    private bool _promotionStarted;

    private async ValueTask<int> PromoteAsync(FiberTask task, long length)
    {
        var store = AsyncStore!;
        var ino = (long)Ino;
        var bytes = _inlineData!;
        _promotionStarted = true; // Failed promotions may leave a physical orphan.
        var rc = await store.OpenAsync(task, ino, FileMode.Create);
        if (rc < 0) return rc;
        rc = await store.TruncateAsync(task, ino, length);
        if (rc < 0) return rc;
        rc = await WriteAll(task, bytes.AsMemory(0, (int)Math.Min(length, bytes.Length)), 0);
        if (rc < 0) return rc;
        rc = await store.FlushAsync(task, ino);
        if (rc < 0) return rc;
        // Until the new payload is durable the inline row is authoritative.
        // An interrupted promotion can be discarded on remount or retried.
        using var scope = EnterMetadataSessionScope(out var session);
        session.UpdateInlinePayload(ino, null, length);
        _inlineData = null;
        InvalidatePendingPayloadReads();
        return 0;
    }

    internal async ValueTask<int> ResizePayloadAsync(FiberTask task, long length, FileMutationContext context)
    {
        var edit = new Edit(this, task.CommonKernel);
        using var lease = await BeginEdit(task, edit);
        if (lease == null) return -(int)Errno.ERESTARTSYS;
        var size = (long)Size;
        var action = SilkSb.Payload.Resize(size, length, _inlineData != null);
        if (action < 0) return action;
        if (action == NativeSilkPayload.Inline) return Truncate(length, context);
        if (length > size)
        {
            SilkSb.Payload.Account((ulong)size, (ulong)length);
            edit.Reserved = length - size;
        }
        var rc = action == NativeSilkPayload.Promote
            ? await PromoteAsync(task, length)
            : await AsyncStore!.TruncateAsync(task, (long)Ino, length);
        if (rc < 0) return rc;

        if (edit.Reserved != 0)
        {
            SilkSb.Payload.Account((ulong)edit.Reserved, 0);
            edit.Reserved = 0;
        }
        Size = (ulong)length;
        MTime = CTime = DateTime.Now;
        MarkMetadataDirty();
        FinalizeExplicitSizeChange(size, length, context);
        return 0;
    }

    // Check immediately before the position/append commit. Any wait causes
    // the caller to resolve its user page and recompute the offset again.
    internal ValueTask<int> PrepareChunkAsync(FiberTask task, long offset, int count, bool noWait)
    {
        if (_editing == 0 && !NeedsPreparation(offset, count, out _, out _))
            return ValueTask.FromResult(0);
        if (noWait) return ValueTask.FromResult(-(int)Errno.EAGAIN);
        return PrepareSlow(task, offset, count);
    }

    private bool NeedsPreparation(long offset, int count, out bool promote, out uint index)
    {
        promote = false;
        index = 0;
        var size = (long)Size;
        var n = SilkSb.Payload.LimitWrite(size, offset, count);
        if (n <= 0) return false;
        if (_inlineData != null)
            return promote = SilkSb.Payload.Write(size, offset, n, true, out _) == NativeSilkPayload.Promote;
        while (n > 0 && NativeFilePageCache.Chunk(offset, n, size, false, out var plan))
        {
            index = plan.Index;
            if (!HasResidentMappingPage(index) &&
                NativeFilePageCache.WritePrefill(plan.Offset, plan.Length, index, size) > 0) return true;
            offset += plan.Length;
            n -= plan.Length;
        }
        return false;
    }

    private async ValueTask<int> PrepareSlow(FiberTask task, long offset, int count)
    {
        using var lease = await BeginEdit(task, new Edit(this, task.CommonKernel));
        if (lease == null) return -(int)Errno.ERESTARTSYS;
        while (NeedsPreparation(offset, count, out var promote, out var page))
        {
            if (promote)
            {
                var rc = await PromoteAsync(task, (long)Size);
                if (rc < 0) return rc;
                continue;
            }
            var start = (long)page * LinuxConstants.PageSize;
            var bytes = new byte[Math.Min(LinuxConstants.PageSize, (long)Size - start)];
            var version = MappingReadVersion;
            var n = await ReadPayloadPageAsync(AsyncStore!, task, start, bytes);
            if (n < 0) return n;
            if (version == MappingReadVersion && !InstallReadMappingPage(page, bytes))
                return -(int)Errno.ENOMEM;
        }
        return 0;
    }

    internal ValueTask<int> SyncPayloadAsync(FiberTask task, LinuxFile file) =>
        FlushAsync(task, file, true);

    internal async ValueTask<int> SyncMappedRangeAsync(FiberTask task, LinuxFile? file, long first, long last)
    {
        if (first < 0 || last < first) return -(int)Errno.EINVAL;
        using var lease = await BeginEdit(task, new Edit(this, task.CommonKernel));
        if (lease == null) return -(int)Errno.ERESTARTSYS;
        return await RunFlushCore(file, null, NativeSilkSync.Facts.Range | NativeSilkSync.Facts.Force,
            false, task, first, last);
    }

    internal async ValueTask<int> ClosePayloadAsync(FiberTask task, LinuxFile file)
    {
        file.PayloadCloseHandled = true;
        return await FlushAsync(task, file, false);
    }

    private async ValueTask<int> FlushAsync(FiberTask task, LinuxFile file, bool force)
    {
        using var lease = await BeginEdit(task, new Edit(this, task.CommonKernel));
        if (lease == null) return -(int)Errno.ERESTARTSYS;
        if (force || LinkCount > 0)
        {
            var facts = NativeSilkSync.Facts.Full;
            if (force) facts |= NativeSilkSync.Facts.Force;
            var rc = await RunFlushCore(file, null, facts, false, task);
            if (rc < 0) return rc;
        }
        return force || _inlineData != null ? 0 : await AsyncStore!.CloseAsync(task, (long)Ino);
    }

    // Only the slot identity, dirty generation and owned bytes cross the
    // worker wait. Never hold a pin or a borrowed page pointer while parked.
    private readonly record struct PageSnapshot(HostPageRef Backing, ulong Version);

    private unsafe bool TrySnapshotPage(AddressSpace mapping, uint index, Span<byte> data, out PageSnapshot snapshot)
    {
        snapshot = default;
        if (mapping.PeekVmPage(index) is not { } page || !page.HostPage.TryPin()) return false;
        try
        {
            if (!page.Dirty) return false;
            snapshot = new PageSnapshot(page.HostPage, _sync.Version(index));
            new ReadOnlySpan<byte>((void*)page.Ptr, data.Length).CopyTo(data);
            return true;
        }
        finally { page.HostPage.Unpin(); }
    }

    private unsafe void FinishPageWrite(AddressSpace mapping, uint index, PageSnapshot snapshot, ReadOnlySpan<byte> data)
    {
        if (!ReferenceEquals(Mapping, mapping) || mapping.PeekVmPage(index) is not { } page ||
            !snapshot.Backing.SameSlot(page.HostPage) || !page.HostPage.TryPin()) return;
        try
        {
            // CPU stores may not have reached SetPageDirty yet. A synchronous
            // unmap can also have flushed a later version during this write.
            if (!new ReadOnlySpan<byte>((void*)page.Ptr, data.Length).SequenceEqual(data))
            {
                if (!page.Dirty) SetPageDirty(index);
                page.Dirty = true;
                return;
            }
            if (!page.Dirty || !_sync.TryComplete(index, snapshot.Version)) return;
            page.Dirty = false;
            if (_sync.Version(index) != 0) page.Dirty = true;
        }
        finally { page.HostPage.Unpin(); }
    }

    private async ValueTask<int> WriteDirtyAsync(FiberTask task, List<uint>? selected, long firstPage, long lastPage)
    {
        const int pageSize = LinuxConstants.PageSize;
        const int maxPages = 16;
        if (Mapping is not { } mapping) return 0;
        var dirty = selected ?? mapping.GetDirtyPageIndicesInRangeOrdered(firstPage, lastPage);
        var snapshots = new PageSnapshot[Math.Min(maxPages, dirty.Count)];
        var bytes = new byte[Math.Min(maxPages, dirty.Count) * pageSize];
        for (var i = 0; i < dirty.Count;)
        {
            var first = dirty[i];
            var start = (long)first * pageSize;
            var count = 0;
            var length = 0;
            while (count < maxPages && i + count < dirty.Count && dirty[i + count] == (long)first + count)
            {
                var index = dirty[i + count];
                var n = (int)Math.Min(pageSize, (long)Size - start - length);
                if (n <= 0 || !TrySnapshotPage(mapping, index, bytes.AsSpan(length, n), out snapshots[count]))
                    break;
                count++;
                length += n;
                if (n < pageSize) break;
            }
            if (count == 0)
            {
                if (mapping.IsDirty(first)) return PayloadError;
                i++;
                continue;
            }
            var rc = await WriteAll(task, bytes.AsMemory(0, length), start);
            if (rc < 0) return rc;
            for (var j = 0; j < count; j++)
            {
                var index = dirty[i + j];
                var n = Math.Min(pageSize, length - j * pageSize);
                FinishPageWrite(mapping, index, snapshots[j], bytes.AsSpan(j * pageSize, n));
            }
            i += count;
        }
        return 0;
    }

    protected internal override ValueTask<int> FlushWritebackToDurableAsync(LinuxFile? linuxFile, FiberTask? task) =>
        task != null && CanWaitForMetadata(task)
            ? RunFlushCore(linuxFile, null, NativeSilkSync.Facts.Force, false, task)
            : base.FlushWritebackToDurableAsync(linuxFile, task);

    private static bool CanWaitForMetadata(FiberTask task) =>
        task.CommonKernel.OwnerThreadId == Environment.CurrentManagedThreadId;

    private sealed class PendingMetadata(SilkInode? dirty) : IDisposable
    {
        internal NativeSilkSession.Ticket? Ticket;
        internal bool Completed;

        public void Dispose()
        {
            Ticket?.Dispose();
            // Retirement can abandon the continuation after Next claimed
            // metadata. Re-publish the current fields at the next flush.
            if (!Completed) dirty?.MarkMetadataDirty();
        }
    }

    private async ValueTask<int> CommitMetadataAsync(FiberTask task, bool remove)
    {
        var scheduler = task.CommonKernel;
        var pending = new PendingMetadata(remove ? null : this);
        using var registration = BrowserSchedulerHostBridge.TrackHostIoRequest(task, pending);
        Action wake = () => scheduler.ScheduleFromAnyThread(() => BrowserSchedulerHostBridge.WakeHostIoWaiters(scheduler));
        while (pending.Ticket == null)
        {
            // Rebuild after backpressure so an intervening unlink or rename
            // cannot be undone by an old link count. Never park with the gate.
            using (EnterMetadataSessionScope(out var session))
            using (var batch = new SilkMetadataStore.SilkMetadataTransaction())
            {
                if (remove) batch.DeleteInode((long)Ino);
                else UpsertInodeMetadata(batch, this);
                pending.Ticket = session.TrySubmit(batch, wake);
            }
            if (pending.Ticket == null)
                await new BrowserSchedulerHostBridge.HostIoWait(task, 2, interruptible: false);
        }

        // An admitted transaction must not be replayed on signal or timeout.
        int rc;
        while ((rc = pending.Ticket.Poll()) == 1)
            await new BrowserSchedulerHostBridge.HostIoWait(task, 30_000, interruptible: false);
        pending.Completed = true;
        return rc;
    }

    private bool _deferRemoval;
    private bool _pendingRemoval;
    internal void DeferRemoval() => _deferRemoval = true;
    internal void ClearDeferredRemoval() => _deferRemoval = false;

    internal async ValueTask<int> DrainRemovalAsync(FiberTask task)
    {
        _deferRemoval = false;
        if (!_pendingRemoval) return 0;
        _pendingRemoval = false;
        // The namespace transaction has already persisted nlink=0. Keep the
        // orphan for recovery if the worker fails or this waiter exits.
        var rc = await AsyncStore!.RemoveAsync(task, (long)Ino);
        if (rc < 0) return rc == -(int)Errno.ERESTARTSYS ? -(int)Errno.EINTR : rc;
        if (CanWaitForMetadata(task)) return await CommitMetadataAsync(task, remove: true);
        using var scope = EnterMetadataSessionScope(out var session);
        session.DeleteInode((long)Ino);
        return 0;
    }
}
