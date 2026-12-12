using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Podish.Core.Graphics;

/// <summary>Backend-neutral completion: CPU or GPU signals once; a timeline identity is optional.</summary>
internal sealed class VirtualGpuFence(KernelScheduler scheduler, object? timeline = null, uint ring = 0,
    ulong sequence = 0, bool signaled = false, bool externallyTimestamped = false)
{
    private readonly object _gate = new();
    private readonly object? _timeline = timeline;
    private readonly uint _ring = ring;
    private readonly ulong _sequence = sequence;
    // sync_fence_info.timestamp_ns uses CLOCK_MONOTONIC, not the scheduler's
    // relative timer or the time at which libsync happens to query the fd.
    private ulong _timestampNs = signaled ? (ulong)scheduler.GuestMonotonicNanoseconds : 0;
    private volatile int _status = signaled ? 1 : 0;
    private List<WeakReference<VirtualGpuFence>>? _dependents;
    private (VirtualGpuFence First, VirtualGpuFence Second)? _dependencies;
    internal AsyncWaitQueue Ready { get; } = new(scheduler);
    internal bool Signaled => _status != 0;
    // GPU retirement is independent of guest signal delivery. Register with
    // the task's async scope but deliberately without a signal wait token:
    // task retirement cancels the scheduler registration, not native work.
    internal async ValueTask<bool> WaitForRetirementAsync(FiberTask task) =>
        await new RetirementAwaiter(this, task);

    private readonly struct RetirementAwaiter(VirtualGpuFence fence, FiberTask task) : INotifyCompletion
    {
        public RetirementAwaiter GetAwaiter() => this;
        public bool IsCompleted => fence.Signaled || task.IsRetiring;
        public bool GetResult() => !task.IsRetiring;
        public void OnCompleted(Action continuation)
        {
            if (!task.TryEnterAsyncOperation(null, out var operation) || operation == null) return;
            if (operation.TryInitialize(continuation))
                operation.TryAddRegistration(TaskAsyncRegistration.From(
                    fence.Ready.RegisterCancelable(operation.CompleteByEvent, task)));
        }
    }

    internal bool Failed => _status < 0;
    internal int Status => _status;
    internal (int Status, ulong TimestampNs) Completion
    {
        get { lock (_gate) return (_status, _timestampNs); }
    }

    internal static VirtualGpuFence FromSnapshot(KernelScheduler scheduler, int status, ulong timestampNs)
    {
        if (status is not (1 or -(int)Errno.EIO)) throw new InvalidDataException("Invalid GPU fence status.");
        var fence = new VirtualGpuFence(scheduler);
        fence._status = status;
        fence._timestampNs = timestampNs;
        return fence;
    }

    private ulong MonotonicNanoseconds() => (ulong)scheduler.GuestMonotonicNanoseconds;

    internal ulong TranslateHostTimestamp(ulong timestampNs) => scheduler.GuestMonotonicFromHostNanoseconds(timestampNs);

    // A pending write may be admitted only by its own real completion
    // dependency (including a sync_file merge). Never trust a guest's
    // unrelated signaled fd as authority for a new publication.
    internal bool Covers(VirtualGpuFence target)
    {
        if (ReferenceEquals(this, target)) return true;
        lock (_gate)
            if (_dependencies == null) return false;
        var pending = new Stack<VirtualGpuFence>();
        var visited = new HashSet<VirtualGpuFence>();
        pending.Push(this);
        while (pending.TryPop(out var next))
        {
            if (ReferenceEquals(next, target)) return true;
            if (!visited.Add(next)) continue;
            if (visited.Count > 4096) return false;
            lock (next._gate)
                if (next._dependencies is { } inputs)
                {
                    pending.Push(inputs.First);
                    pending.Push(inputs.Second);
                }
        }
        return false;
    }

    internal bool TryMerge(VirtualGpuFence other, out VirtualGpuFence merged)
    {
        merged = _sequence > other._sequence ? this : other;
        return _timeline != null && ReferenceEquals(_timeline, other._timeline) && _ring == other._ring;
    }

    internal VirtualGpuFence Merge(VirtualGpuFence other)
    {
        if (ReferenceEquals(this, other)) return this;
        // A completed successful input may be elided only when the other
        // fence has an ordinary future signal or a known successful time.
        // A pending composite can still propagate an *earlier* signal time.
        var firstCompletion = Completion;
        var secondCompletion = other.Completion;
        if (firstCompletion.Status == 1 &&
            other.MergeWithCompletedSuccess(this, firstCompletion.TimestampNs) is { } firstResult)
            return firstResult;
        if (secondCompletion.Status == 1 &&
            MergeWithCompletedSuccess(other, secondCompletion.TimestampNs) is { } secondResult)
            return secondResult;

        // Sequence identity alone does not establish either an input's
        // real completion time or its success. Preserve both dependencies.
        var merged = new VirtualGpuFence(scheduler) { _dependencies = (this, other) };
        var weak = new WeakReference<VirtualGpuFence>(merged);
        RegisterDependent(weak);
        other.RegisterDependent(weak);
        return merged;
    }

    private VirtualGpuFence? MergeWithCompletedSuccess(VirtualGpuFence completed, ulong timestamp)
    {
        lock (_gate)
        {
            // A presentation backend may report an already elapsed hardware
            // timestamp after the callback/BO retirement has arrived.
            if (_status == 0 && _dependencies == null && !externallyTimestamped) return this;
            if (_status == 1) return _timestampNs >= timestamp ? this : completed;
            return null;
        }
    }

    private void RegisterDependent(WeakReference<VirtualGpuFence> dependent)
    {
        lock (_gate)
        {
            if (!Signaled)
            {
                _dependents ??= [];
                if (_dependents.Count >= 128)
                    _dependents.RemoveAll(weak => !weak.TryGetTarget(out _));
                _dependents.Add(dependent);
                return;
            }
        }
        if (dependent.TryGetTarget(out var merged) && merged.MergeCompletion() is { } completion)
            merged.Complete(completion.Status, completion.TimestampNs);
    }

    private (int Status, ulong TimestampNs)? MergeCompletion()
    {
        lock (_gate)
        {
            if (_dependencies is not { } inputs) return null;
            var first = inputs.First.Completion;
            var second = inputs.Second.Completion;
            if (first.Status == 0 || second.Status == 0) return null;
            return (first.Status < 0 || second.Status < 0 ? -(int)Errno.EIO : 1,
                Math.Max(first.TimestampNs, second.TimestampNs));
        }
    }

    internal void Signal() => Complete(1);

    // Host-only: exact output timestamp, not the delivery/retirement time.
    // Guest ioctl callers cannot supply a timestamp.
    internal void SignalAt(ulong timestampNs)
    {
        if (!externallyTimestamped || timestampNs == 0 || timestampNs > MonotonicNanoseconds())
        {
            Fail();
            return;
        }
        Complete(1, timestampNs);
    }

    // HWC2-on-1 also uses HWC1 retire as a safe-reuse dependency.
    // A discarded replacement is not a GPU error, and has no display time.
    // Only the host retirement path may complete successfully with zero;
    // guest SIGNAL and other ordinary fences always use their actual time.
    internal void SignalDiscardedRetirement()
    {
        if (!externallyTimestamped)
            throw new InvalidOperationException("Not an externally timestamped fence.");
        Complete(1, 0);
    }

    internal void Fail() => Complete(-(int)Errno.EIO);

    private void Complete(int status, ulong? timestampNs = null)
    {
        // No CLR ThreadPool or browser event loop is needed to propagate
        // fence merges. Iterative propagation avoids guest-built deep
        // dependency chains recursively exhausting the native stack.
        var pending = new Stack<(VirtualGpuFence Fence, int Status, ulong? TimestampNs)>();
        pending.Push((this, status, timestampNs));
        while (pending.TryPop(out var item))
        {
            var fence = item.Fence;
            List<WeakReference<VirtualGpuFence>>? dependents;
            lock (fence._gate)
            {
                if (fence.Signaled) continue;
                fence._timestampNs = item.TimestampNs ?? fence.MonotonicNanoseconds();
                fence._status = item.Status;
                dependents = fence._dependents;
                fence._dependents = null;
                fence._dependencies = null;
            }
            if (fence.Scheduler.IsSchedulerThread) fence.Ready.Set();
            else fence.Scheduler.ScheduleFromAnyThread(fence.Ready.Set);
            if (dependents == null) continue;
            foreach (var weak in dependents)
                if (weak.TryGetTarget(out var merged) && merged.MergeCompletion() is { } result)
                    pending.Push((merged, result.Status, result.TimestampNs));
        }
    }

    private KernelScheduler Scheduler => scheduler;

}

/// <summary>Linux sync_file ABI over virtual GPU completions. No renderer or native context is required.</summary>
internal static class VirtualGpuSyncFile
{
    private const int Invalid = -(int)Errno.EINVAL, Fault = -(int)Errno.EFAULT, Missing = -(int)Errno.ENOENT;
    private static bool Read(Engine cpu, ulong address, Span<byte> bytes) => cpu.CopyFromUser(address, bytes);
    private static bool Write(Engine cpu, ulong address, ReadOnlySpan<byte> bytes) => cpu.CopyToUser(address, bytes);
    private static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static void Put(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    internal static LinuxFile RestoreSnapshot(SyscallManager syscalls, KernelScheduler scheduler, ReadOnlySpan<byte> record)
    {
        if (record.Length != 49 || record[0] != 1) throw new InvalidDataException("Invalid GPU fence snapshot.");
        int status = BinaryPrimitives.ReadInt32LittleEndian(record[1..]);
        ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(record[5..]);
        var fence = VirtualGpuFence.FromSnapshot(scheduler, status, timestamp);
        var name = record[13..45].ToArray();
        if (name[^1] != 0 || record[45] > 1 || record[46] != 0 || record[47] != 0 || record[48] != 0)
            throw new InvalidDataException("Invalid GPU fence snapshot.");
        return CreateFile(syscalls, fence, record[45] != 0, name);
    }

    internal static LinuxFile CreateFile(SyscallManager syscalls, VirtualGpuFence fence, bool guestSignal = false, byte[]? name = null)
    {
        var inode = new FenceInode(syscalls.MemfdSuperBlock, fence, guestSignal, name);
        return new LinuxFile(new Dentry("anon_inode:[sync_file]", inode, null, inode.SuperBlock), FileFlags.O_RDONLY, syscalls.AnonMount);
    }

    internal static int CreateGuestReleaseFence(FiberTask task, ulong arg)
    {
        Span<byte> result = stackalloc byte[4];
        var fence = new VirtualGpuFence(task.CommonKernel, externallyTimestamped: true);
        return WriteFd(task, arg, result, 0, CreateFenceFd(task, fence, guestSignal: true));
    }

    internal static int SignalGuestReleaseFence(FiberTask task, ulong arg)
    {
        Span<byte> data = stackalloc byte[4];
        if (!Read(task.CPU, arg, data)) return Fault;
        var file = task.Process.Syscalls.PinFD(unchecked((int)U32(data, 0)), task);
        if (file == null) return -(int)Errno.EBADF;
        try
        {
            if (file.OpenedInode is not FenceInode { GuestSignal: true } fence) return Invalid;
            fence.Fence.Signal();
            return 0;
        }
        finally { file.Close(); }
    }

    internal static int CreateFenceFd(FiberTask task, VirtualGpuFence? fence, bool guestSignal = false, byte[]? name = null)
    {
        var syscalls = task.Process.Syscalls;
        var file = CreateFile(syscalls, fence ?? new VirtualGpuFence(task.CommonKernel, signaled: true), guestSignal, name);
        return syscalls.AllocFD(file, closeOnExec: true, task: task);
    }

    internal static int WriteFd(FiberTask task, ulong arg, Span<byte> data, int offset, int fd)
    {
        if (fd < 0) return fd;
        Put(data, offset, (uint)fd);
        if (Write(task.CPU, arg, data)) return 0;
        task.Process.Syscalls.TryFreeFD(fd, task);
        return Fault;
    }

    internal static bool IsFenceFd(FiberTask task, int fd)
    {
        var file = task.Process.Syscalls.PinFD(fd, task);
        if (file == null) return false;
        try { return GetFence(file) != null; }
        finally { file.Close(); }
    }

    internal static VirtualGpuFence? GetFence(LinuxFile? file) => (file?.OpenedInode as FenceInode)?.Fence;

    internal static VirtualGpuFence? GetGuestReleaseFence(LinuxFile? file) =>
        file?.OpenedInode is FenceInode { GuestSignal: true } inode && !inode.Fence.Signaled ? inode.Fence : null;

    private sealed class FenceInode : Inode, ITaskWaitSource, IPollNotificationSource, IDeviceAnonymousSnapshot
    {
        private readonly byte[]? _name;

        internal FenceInode(SuperBlock superBlock, VirtualGpuFence fence, bool guestSignal, byte[]? name)
        {
            Fence = fence;
            GuestSignal = guestSignal;
            _name = name;
            SuperBlock = superBlock;
            Type = InodeType.File;
            Mode = 0x100;
            AnonymousInodeLifecycle.Initialize(this, "GPU sync file");
        }

        internal VirtualGpuFence Fence { get; }
        internal bool GuestSignal { get; }

        string IDeviceAnonymousSnapshot.SnapshotDevicePath => "/dev/" + SharedGpuBackingDevice.Name;
        byte[] IDeviceAnonymousSnapshot.CaptureAnonymousSnapshot()
        {
            var (status, timestamp) = Fence.Completion;
            // In-flight host work and guest-signaled dependencies cannot retain
            // their producer across restore. Report an explicit terminal error.
            if (status == 0) { status = -(int)Errno.EIO; timestamp = 0; }
            var record = new byte[49];
            record[0] = 1;
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(1), status);
            BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(5), timestamp);
            if (_name is { } name) name.CopyTo(record, 13);
            else "podish-gpu-completion"u8.CopyTo(record.AsSpan(13));
            record[45] = GuestSignal ? (byte)1 : (byte)0;
            return record;
        }

        public override void Release(LinuxFile file)
        {
            base.Release(file);
            AnonymousInodeLifecycle.CloseAliasesAndFinalize(this, "GPU sync file close");
        }

        // Linux sync_file_poll reports readable for every terminal fence, including errors.
        // The fence status remains available through SYNC_IOC_FILE_INFO.
        public override short Poll(LinuxFile file, short events) =>
            Fence.Signaled ? (short)(events & PollEvents.POLLIN) : (short)0;

        public bool RegisterWait(LinuxFile file, FiberTask task, Action callback, short events) =>
            RegisterWaitHandle(file, task, callback, events) != null;

        public IDisposable? RegisterWaitHandle(LinuxFile file, FiberTask task, Action callback, short events) =>
            QueueReadinessRegistration.RegisterHandle(callback, task, events,
                new QueueReadinessWatch(PollEvents.POLLIN, () => Fence.Signaled, Fence.Ready));

        IDisposable IPollNotificationSource.SubscribePoll(LinuxFile file, IReadyDispatcher dispatcher,
            Func<short, bool> notify, short interests, bool exclusive) =>
            Fence.Ready.SubscribePoll(dispatcher, notify, interests, exclusive);

        public override int Ioctl(LinuxFile file, FiberTask task, uint request, ulong arg)
        {
            const uint syncFileMerge = 0xc0303e03;
            const uint syncFileInfo = 0xc0383e04;
            if (request == syncFileMerge)
            {
                Span<byte> merge = stackalloc byte[48];
                if (!Read(task.CPU, arg, merge)) return Fault;
                if (U32(merge, 40) != 0 || U32(merge, 44) != 0) return Invalid;
                var other = task.Process.Syscalls.PinFD(unchecked((int)U32(merge, 32)), task);
                if (other == null) return Missing;
                try
                {
                    if (GetFence(other) is not { } fence) return Missing;
                    var name = merge[..32].ToArray();
                    name[^1] = 0;
                    // A sync_file wrapper returned by the public ABI carries no permission to signal a guest fence.
                    var fd = CreateFenceFd(task, Fence.Merge(fence), name: name);
                    return WriteFd(task, arg, merge, 36, fd);
                }
                finally { other.Close(); }
            }

            if (request != syncFileInfo) return -(int)Errno.ENOTTY;
            Span<byte> data = stackalloc byte[56];
            if (!Read(task.CPU, arg, data)) return Fault;
            if (U32(data, 36) != 0 || U32(data, 44) != 0) return Invalid;

            var completion = Fence.Completion;
            var status = unchecked((uint)completion.Status);
            if (U32(data, 40) != 0)
            {
                Span<byte> detail = stackalloc byte[80];
                detail.Clear();
                "completion"u8.CopyTo(detail);
                "podish-gpu"u8.CopyTo(detail[32..]);
                Put(detail, 64, status);
                BinaryPrimitives.WriteUInt64LittleEndian(detail[72..], completion.TimestampNs);
                if (!Write(task.CPU, U64(data, 48), detail)) return Fault;
            }

            data[..32].Clear();
            if (_name is { } nameBytes) nameBytes.CopyTo(data);
            else "podish-gpu-completion"u8.CopyTo(data);
            Put(data, 32, status);
            Put(data, 40, 1);
            return Write(task.CPU, arg, data) ? 0 : Fault;
        }
    }
}
