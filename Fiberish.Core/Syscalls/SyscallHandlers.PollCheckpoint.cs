using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal static ICheckpointFileWait RestorePollWait(FiberTask task, CheckpointWait wait)
    {
        if (wait.Kind != "poll" || wait.Bitset > 65536 || wait.FileData == null ||
            wait.FileData.Length != 9L + 12L * wait.Bitset || wait.FileData[0] > 1 ||
            (wait.Bitset != 0 && !task.CPU.IsUserRange(wait.FileArgument, 8UL * wait.Bitset)))
            throw new InvalidDataException("Invalid poll wait checkpoint.");
        var data = wait.FileData;
        ulong? oldMask = data[0] == 1 ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(1)) : null;
        if (oldMask == null && BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(1)) != 0)
            throw new InvalidDataException("Invalid poll signal mask.");
        var waitState = new CheckpointPollWait(task, task.Process.Syscalls, wait.FileArgument, wait.Bitset,
            oldMask, wait.FileTimed);
        waitState.ValidateImage(data);
        return waitState;
    }

    private sealed class CheckpointPollWait(FiberTask task, SyscallManager syscalls, ulong address,
        uint count, ulong? oldMask, bool timed) : ICheckpointFileWait
    {
        private (int Fd, short Events, LinuxFile? File)[]? _entries;

        public IDisposable Register(Action ready)
        {
            var registrations = new List<IDisposable>();
#if FIBER_NATIVE_KERNEL
            var pins = new List<LinuxFile>();
#endif
            var entries = new (int Fd, short Events, LinuxFile? File)[checked((int)count)];
            try
            {
                using var scope = EpollCheckpointRegistrations.PollRegistrationScope(task);
                for (var i = 0; i < entries.Length; i++)
                {
                    var pfd = ReadStruct<Pollfd>(task.CPU, address + (ulong)i * 8);
#if FIBER_NATIVE_KERNEL
                    var file = pfd.Fd >= 0 ? syscalls.PinFD(pfd.Fd, task) : null;
                    if (file != null) pins.Add(file);
#else
                    var file = pfd.Fd >= 0 ? syscalls.GetFD(pfd.Fd, task) : null;
#endif
                    entries[i] = (pfd.Fd, pfd.Events, file);
                    if (file == null) continue;
                    var dispatcher = new SchedulerReadyDispatcher(task.CommonKernel);
                    var registration = file.IoInode switch
                    {
                        SignalFdInode signal => signal.RegisterWaitHandle(task, ready, pfd.Events),
                        ITaskWaitSource source => source.RegisterWaitHandle(file, task, ready, pfd.Events),
                        IDispatcherWaitSource source => source.RegisterWaitHandle(file, dispatcher, ready, pfd.Events),
                        { } inode => inode.RegisterWaitHandle(file, ready, pfd.Events),
                        _ => null
                    };
                    if (registration != null) registrations.Add(registration);
                }
                _entries = entries;
#if FIBER_NATIVE_KERNEL
                return new PollRegistrations(registrations, pins);
#else
                return new PollRegistrations(registrations);
#endif
            }
            catch
            {
                foreach (var registration in registrations) registration.Dispose();
#if FIBER_NATIVE_KERNEL
                foreach (var pin in pins) pin.Close();
#endif
                throw;
            }
        }

        public CheckpointWait Capture()
        {
            if (count > 65536 || _entries == null || _entries.Length != count)
                throw new NotSupportedException("Unsupported poll descriptor count.");
            var data = new byte[checked(9 + _entries.Length * 12)];
            if (oldMask is ulong mask)
            {
                data[0] = 1;
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(1), mask);
            }
            var aliases = new Dictionary<LinuxFile, int>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < _entries.Length; i++)
            {
                var (fd, events, file) = _entries[i];
                var pfd = ReadStruct<Pollfd>(task.CPU, address + (ulong)i * 8);
                if (pfd.Fd != fd || pfd.Events != events ||
                    (fd >= 0 && (file == null || !ReferenceEquals(file, syscalls.GetFD(fd, task)))))
                    throw new CheckpointNotQuiescentException("Poll descriptors changed while waiting.");
                var group = -1;
                if (file != null && !aliases.TryGetValue(file, out group))
                    aliases.Add(file, group = aliases.Count);
                var entry = data.AsSpan(9 + 12 * i, 12);
                BinaryPrimitives.WriteInt32LittleEndian(entry, fd);
                BinaryPrimitives.WriteInt16LittleEndian(entry[4..], events);
                BinaryPrimitives.WriteInt32LittleEndian(entry[8..], group);
            }
            return new CheckpointWait { Kind = "poll", FileArgument = address, Bitset = count,
                FileData = data, FileTimed = timed };
        }

        internal void ValidateImage(byte[] data)
        {
            var aliases = new Dictionary<LinuxFile, int>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < count; i++)
            {
                var item = data.AsSpan(9 + 12 * (int)i, 12);
                var fd = BinaryPrimitives.ReadInt32LittleEndian(item);
                var events = BinaryPrimitives.ReadInt16LittleEndian(item[4..]);
                var group = BinaryPrimitives.ReadInt32LittleEndian(item[8..]);
                var pfd = ReadStruct<Pollfd>(task.CPU, address + (ulong)i * 8);
                if (item[6] != 0 || item[7] != 0 || pfd.Fd != fd || pfd.Events != events)
                    throw new InvalidDataException("Poll descriptor image mismatch.");
                if (fd < 0)
                {
                    if (group != -1) throw new InvalidDataException("Invalid ignored poll descriptor.");
                    continue;
                }
                var file = syscalls.GetFD(fd, task) ?? throw new InvalidDataException("Missing poll descriptor.");
                if (!aliases.TryGetValue(file, out var expected)) aliases.Add(file, expected = aliases.Count);
                if (group != expected) throw new InvalidDataException("Poll description alias mismatch.");
            }
        }

        public int? Complete(WakeReason reason)
        {
            _entries = null;
            if (reason == WakeReason.Signal) return Finish(-(int)Errno.ERESTARTSYS);
            var ready = ScanPoll(syscalls, task.CPU, address, count, task);
            if (ready > 0 || reason == WakeReason.Timer) return Finish(ready);
            return null;
        }

        private int Finish(int result)
        {
            if (oldMask is ulong mask) RestoreEpollSignalMask(task, mask, result);
            return result;
        }
    }

#if FIBER_NATIVE_KERNEL
    private sealed class PollRegistrations(List<IDisposable> registrations, List<LinuxFile> pins) : IDisposable
#else
    private sealed class PollRegistrations(List<IDisposable> registrations) : IDisposable
#endif
    {
        public void Dispose()
        {
            foreach (var registration in registrations) registration.Dispose();
            registrations.Clear();
#if FIBER_NATIVE_KERNEL
            foreach (var pin in pins) pin.Close();
            pins.Clear();
#endif
        }
    }
}
