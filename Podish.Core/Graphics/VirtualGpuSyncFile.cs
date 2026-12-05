using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Podish.Core.Graphics;

/// <summary>Backend-neutral completion: CPU or GPU signals once; a timeline identity is optional.</summary>
internal sealed class VirtualGpuFence(KernelScheduler scheduler, object? timeline = null, uint ring = 0,
    ulong sequence = 0, bool signaled = false)
{
    private readonly object _gate = new();
    private readonly object? _timeline = timeline;
    private readonly uint _ring = ring;
    private readonly ulong _sequence = sequence;
    private volatile bool _signaled = signaled;
    private TaskCompletionSource? _completion;
    private (VirtualGpuFence First, VirtualGpuFence Second)? _dependencies;
    internal AsyncWaitQueue Ready { get; } = new(scheduler);
    internal bool Signaled => _signaled;

    internal bool TryMerge(VirtualGpuFence other, out VirtualGpuFence merged)
    {
        merged = _sequence > other._sequence ? this : other;
        return _timeline != null && ReferenceEquals(_timeline, other._timeline) && _ring == other._ring;
    }

    internal VirtualGpuFence Merge(VirtualGpuFence other)
    {
        if (ReferenceEquals(this, other) || other.Signaled) return this;
        if (Signaled) return other;
        if (TryMerge(other, out var later)) return later;

        var merged = new VirtualGpuFence(scheduler) { _dependencies = (this, other) };
        _ = Task.WhenAll(Completion(), other.Completion()).ContinueWith(static (_, state) =>
        {
            if (((WeakReference<VirtualGpuFence>)state!).TryGetTarget(out var fence) &&
                fence._dependencies is { } inputs && inputs.First.Signaled && inputs.Second.Signaled)
                fence.Signal();
        }, new WeakReference<VirtualGpuFence>(merged), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return merged;
    }

    private Task Completion()
    {
        lock (_gate)
            return _signaled ? Task.CompletedTask : (_completion ??= new TaskCompletionSource()).Task;
    }

    internal void Signal()
    {
        TaskCompletionSource? completion;
        lock (_gate)
        {
            if (_signaled) return;
            _signaled = true;
            completion = _completion;
            _completion = null;
            _dependencies = null;
        }
        completion?.SetResult();
        if (scheduler.IsSchedulerThread) Ready.Set();
        else scheduler.ScheduleFromAnyThread(Ready.Set);
    }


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

    internal static int CreateGuestReleaseFence(FiberTask task, ulong arg)
    {
        Span<byte> result = stackalloc byte[4];
        var fence = new VirtualGpuFence(task.CommonKernel);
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
        var inode = new FenceInode(syscalls.MemfdSuperBlock, fence ?? new VirtualGpuFence(task.CommonKernel, signaled: true),
            guestSignal, name);
        var file = new LinuxFile(new Dentry("anon_inode:[sync_file]", inode, null, inode.SuperBlock), FileFlags.O_RDONLY, syscalls.AnonMount);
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

    internal static VirtualGpuFence? GetFence(LinuxFile? file) => (file?.OpenedInode as FenceInode)?.Fence;

    private sealed class FenceInode : Inode, ITaskWaitSource, IPollNotificationSource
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

        public override void Release(LinuxFile file)
        {
            base.Release(file);
            AnonymousInodeLifecycle.CloseAliasesAndFinalize(this, "GPU sync file close");
        }

        public override short Poll(LinuxFile file, short events) => Fence.Signaled ? (short)(events & PollEvents.POLLIN) : (short)0;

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

            var status = Fence.Signaled ? 1u : 0u;
            if (U32(data, 40) != 0)
            {
                Span<byte> detail = stackalloc byte[80];
                detail.Clear();
                "completion"u8.CopyTo(detail);
                "podish-gpu"u8.CopyTo(detail[32..]);
                Put(detail, 64, status);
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
