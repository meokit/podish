using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    /// <summary>Registers the three Android Binder contexts on the mounted devtmpfs.</summary>
    public void RegisterAndroidBinderDevices()
    {
        RegisterVirtualCharacterDevice("binder", sb => new BinderDeviceInode(sb, 63));
        RegisterVirtualCharacterDevice("hwbinder", sb => new BinderDeviceInode(sb, 62));
        RegisterVirtualCharacterDevice("vndbinder", sb => new BinderDeviceInode(sb, 61));
    }

    public void RegisterGuestKmsg()
    {
        RegisterVirtualCharacterDevice("kmsg", sb => new GuestKmsgInode(sb, Logger, debug: false));
        RegisterVirtualCharacterDevice("kmsg_debug", sb => new GuestKmsgInode(sb, Logger, debug: true));
    }

    public void RegisterAndroidEntropyDevice()
    {
        // Android's prng_seeder expects a read-only entropy device owned by its service UID.
        // RandomInode uses the host cryptographic random source, including Web Crypto in browsers.
        RegisterVirtualCharacterDevice("hw_random", sb => new RandomInode(sb)
        {
            Ino = 0x0ab7,
            Rdev = 0x0ab7,
            Mode = 0x100,
            Uid = 1092,
            Gid = 1092
        });
    }

    internal LinuxFile? PinBinderTransferFile(FiberTask task, int fd)
    {
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
        var file = GetTaskFdTable(task).PinFile(fd);
        if (file == null) return null;
#else
        var file = GetFD(fd, task);
        if (file == null) return null;
        file.Get();
#endif
        // Ordinary file descriptions are owned by their reference count. Binder fds are
        // process-bound and cannot be delivered to a peer through the Binder context.
        if (file.GetType() == typeof(LinuxFile) && !file.IsPathOnly && file.OpenedInode is not BinderDeviceInode)
            return file;
        file.Close();
        return null;
    }

    internal int InstallBinderTransferFiles(FiberTask task, IReadOnlyList<LinuxFile> files,
        bool[] parcelOwned, Func<int[], bool> writeFixups, out BinderParcelFdObligation? releaseParcelFds)
    {
        releaseParcelFds = null;
        var table = GetTaskFdTable(task);
        var owner = task.Process;
        var limit = owner.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var nofile)
            ? nofile.Soft : ulong.MaxValue;
        var fds = new int[files.Count];
        var slotIdentities = new object?[files.Count];
        var reservations = 0;
        try
        {
            for (; reservations < files.Count; reservations++)
            {
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
                var fd = table.Reserve(limit);
                if (fd < 0) return fd;
#else
                var fd = 0;
                while ((ulong)fd < limit && (table.Fds.ContainsKey(fd) || table.IsReserved(fd))) fd++;
                if ((ulong)fd >= limit) return -(int)Errno.EMFILE;
                table.Reserve(fd);
#endif
                fds[reservations] = fd;
            }

            if (!writeFixups(fds)) return -(int)Errno.EFAULT;
            for (var i = 0; i < fds.Length; i++)
            {
                var file = files[i];
                file.Get();
#if FIBER_AARCH64_SMP || FIBER_NATIVE_KERNEL
                slotIdentities[i] = table.PublishReserved(fds[i], file, closeOnExec: true);
#else
                table.Fds.Add(fds[i], file);
                table.CloseOnExec.Add(fds[i]);
                slotIdentities[i] = table.BinderSlotIdentity(fds[i], file);
#endif
            }
            if (Array.IndexOf(parcelOwned, true) >= 0)
                releaseParcelFds = BinderParcelFdObligation.Create(table, owner, files, fds, parcelOwned, slotIdentities);
            return 0;
        }
        finally
        {
            for (var i = 0; i < reservations; i++) table.Unreserve(fds[i]);
        }
    }

    internal sealed class BinderParcelFdObligation
    {
        private readonly SharedFdTable _table;
        private readonly Process _owner;
        private readonly List<(int Fd, LinuxFile File, object Identity)> _entries;
        private BinderParcelFdObligation(SharedFdTable table, Process owner, List<(int, LinuxFile, object)> entries)
        { _table = table; _owner = owner; _entries = entries; }

        internal static BinderParcelFdObligation Create(SharedFdTable table, Process owner,
            IReadOnlyList<LinuxFile> files, int[] fds, bool[] parcelOwned, object?[] slotIdentities)
        {
            var entries = new List<(int, LinuxFile, object)>();
            for (int i = 0; i < fds.Length; i++)
                if (parcelOwned[i]) entries.Add((fds[i], files[i], slotIdentities[i]
                    ?? throw new InvalidOperationException("Binder parcel FD disappeared during installation.")));
            return new BinderParcelFdObligation(table, owner, entries);
        }

        internal List<(int Fd, LinuxFile File)> Capture(Process expectedOwner)
        {
            if (!ReferenceEquals(_owner, expectedOwner) || !ReferenceEquals(_table, expectedOwner.Syscalls.CurrentFdTable))
                throw new NotSupportedException("Binder parcel FD table is not the captured owner table.");
            return _entries.Where(entry => ReferenceEquals(_table.BinderSlotIdentity(entry.Fd, entry.File), entry.Identity))
                .Select(entry => (entry.Fd, entry.File)).ToList();
        }

        internal static BinderParcelFdObligation Restore(FiberTask task, IEnumerable<(int Fd, LinuxFile File)> entries)
        {
            var table = task.Process.Syscalls.GetTaskFdTable(task);
            var result = new List<(int, LinuxFile, object)>();
            foreach (var (fd, file) in entries)
                result.Add((fd, file, table.BinderSlotIdentity(fd, file) ?? throw new InvalidDataException("Binder parcel FD slot identity mismatch.")));
            return new BinderParcelFdObligation(table, task.Process, result);
        }

        internal void Release()
        {
            foreach (var (fd, file, identity) in _entries)
                if (_table.RemoveBinderSlot(fd, file, identity) is { } removed) CloseOwnedFile(removed, _owner);
        }
    }
}
