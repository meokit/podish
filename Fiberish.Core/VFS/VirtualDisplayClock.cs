using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;

namespace Fiberish.VFS;

/// <summary>One latest display edge for the primary hardware composer. Never queue missed frames.</summary>
public sealed class VirtualDisplayClock
{
    private volatile ClockInode? _device;

    public void Register(SyscallManager syscalls, KernelScheduler scheduler) =>
        syscalls.RegisterVirtualCharacterDevice("podish-vsync", sb => _device = new ClockInode(sb, scheduler));

    public void Publish(long guestNanoseconds)
    {
        if (guestNanoseconds > 0) _device?.Publish(guestNanoseconds);
    }

    internal sealed class ClockInode : Inode, ITaskWaitSource, IPollNotificationSource
    {
        private readonly KernelScheduler _scheduler;
        private readonly AsyncWaitQueue _ready;
        private readonly Action _notify;
        private long _latest;

        internal ClockInode(SuperBlock sb, KernelScheduler scheduler)
        {
            SuperBlock = sb;
            Type = InodeType.CharDev;
            Mode = 0x124; // 0444
            Rdev = 0xf004;
            Ino = 0x20000 + Rdev;
            _scheduler = scheduler;
            _ready = new AsyncWaitQueue(scheduler, urgent: true);
            _notify = () => { if (HasTick()) _ready.Signal(); };
        }

        internal void Publish(long timestamp)
        {
            if (Interlocked.Exchange(ref _latest, timestamp) == 0)
                _scheduler.RunIngress(_notify, urgent: true);
        }

        private bool HasTick() => Volatile.Read(ref _latest) != 0;

        public override int ReadToHost(FiberTask? task, LinuxFile file, Span<byte> buffer, long offset)
        {
            if (buffer.Length < sizeof(long)) return -(int)Errno.EINVAL;
            _ready.Reset();
            long timestamp = Interlocked.Exchange(ref _latest, 0);
            if (timestamp == 0) return -(int)Errno.EAGAIN;
            BinaryPrimitives.WriteInt64LittleEndian(buffer, timestamp);
            return sizeof(long);
        }

        public override short Poll(LinuxFile file, short events) =>
            (short)(HasTick() ? events & LinuxConstants.POLLIN : 0);

        bool ITaskWaitSource.RegisterWait(LinuxFile file, FiberTask task, Action callback, short events) =>
            ((ITaskWaitSource)this).RegisterWaitHandle(file, task, callback, events) != null;

        IDisposable? ITaskWaitSource.RegisterWaitHandle(LinuxFile file, FiberTask task, Action callback, short events) =>
            QueueReadinessRegistration.RegisterHandle(callback, task, events,
                new QueueReadinessWatch(LinuxConstants.POLLIN, HasTick, _ready, _ready.Reset));

        IDisposable IPollNotificationSource.SubscribePoll(LinuxFile file, IReadyDispatcher dispatcher,
            Func<short, bool> notify, short interests, bool exclusive) =>
            _ready.SubscribePoll(dispatcher, notify, interests, exclusive);
    }
}
