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

    internal LinuxFile? PinBinderTransferFile(FiberTask task, int fd)
    {
#if FIBER_AARCH64_SMP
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
        Func<int[], bool> writeFixups)
    {
        var table = GetTaskFdTable(task);
        var limit = task.Process.TryGetResourceLimit(LinuxConstants.RLIMIT_NOFILE, out var nofile)
            ? nofile.Soft : ulong.MaxValue;
        var fds = new int[files.Count];
        var reservations = 0;
        try
        {
            for (; reservations < files.Count; reservations++)
            {
#if FIBER_AARCH64_SMP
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
#if FIBER_AARCH64_SMP
                table.PublishReserved(fds[i], file, closeOnExec: true);
#else
                table.Fds.Add(fds[i], file);
                table.CloseOnExec.Add(fds[i]);
#endif
            }
            return 0;
        }
        finally
        {
            for (var i = 0; i < reservations; i++) table.Unreserve(fds[i]);
        }
    }
}
