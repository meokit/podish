using System.Buffers;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private static async ValueTask<int> SysProcessVmReadv(Engine engine, int pid, ulong localAddress, ulong localCount,
        ulong remoteAddress, ulong remoteCount, ulong flags)
    {
        if (flags != 0 || localCount > 1024 || remoteCount > 1024) return -(int)Errno.EINVAL;
        if (localCount == 0 || remoteCount == 0) return 0;
        if (engine.Owner is not FiberTask task || pid <= 0) return -(int)Errno.ESRCH;
        if (pid != task.Process.TGID && pid != task.TID)
        {
            var target = task.CommonKernel.GetTask(pid);
            if (target == null || target.Exited || target.IsRetiring) return -(int)Errno.ESRCH;
            if (!ReferenceEquals(target.Process, task.Process)) return -(int)Errno.EPERM;
        }

        var (local, error) = await ReadFileIovecsAsync(engine, localAddress, (int)localCount);
        if (error != 0) return error;
        var localLease = new TaskIoBuffer<Iovec>(local!);
        try
        {
            if (Array.FindIndex(local!, 0, (int)localCount, static vector => vector.Len != 0) < 0) return 0;
            var (remote, remoteError) = await localLease.Track(ReadFileIovecsAsync(engine, remoteAddress,
                (int)remoteCount, validateVectorAddresses: false), task);
            if (remoteError != 0) return remoteError;
            var remoteLease = new TaskIoBuffer<Iovec>(remote!);
            try
            {
                var copy = CopyProcessVectors(task, new ArraySegment<Iovec>(local!, 0, (int)localCount),
                    new ArraySegment<Iovec>(remote!, 0, (int)remoteCount));
                return await localLease.Track(remoteLease.Track(copy, task), task);
            }
            finally
            {
                remoteLease.Dispose();
            }
        }
        finally
        {
            localLease.Dispose();
        }
    }

    private static async ValueTask<int> CopyProcessVectors(FiberTask task,
        ArraySegment<Iovec> local, ArraySegment<Iovec> remote)
    {
        var engine = task.CPU;
        var temporary = ArrayPool<byte>.Shared.Rent(LinuxConstants.PageSize);
        var buffer = new TaskIoBuffer<byte>(temporary);
        try
        {
            int total = 0, localIndex = 0, remoteIndex = 0;
            uint localOffset = 0, remoteOffset = 0;
            while (localIndex < local.Count && remoteIndex < remote.Count)
            {
                var destination = local[localIndex];
                var source = remote[remoteIndex];
                if (localOffset == destination.Len)
                {
                    localIndex++;
                    localOffset = 0;
                    continue;
                }
                if (remoteOffset == source.Len)
                {
                    remoteIndex++;
                    remoteOffset = 0;
                    continue;
                }

                var to = destination.BaseAddr + localOffset;
                var from = source.BaseAddr + remoteOffset;
                // Limit each copy to one source and destination page so a later fault preserves
                // both byte counts and earlier writes.
                var pageBytes = LinuxConstants.PageSize - (uint)(to & LinuxConstants.PageOffsetMask);
                pageBytes = Math.Min(pageBytes, LinuxConstants.PageSize - (uint)(from & LinuxConstants.PageOffsetMask));
                var count = Math.Min(pageBytes, Math.Min(destination.Len - localOffset, source.Len - remoteOffset));
                var memory = temporary.AsMemory(0, (int)count);
                var error = await buffer.Track(engine.CopyUserIoAsync(from, memory, write: false), task);
                if (error == 0)
                    error = await buffer.Track(engine.CopyUserIoAsync(to, memory, write: true), task);
                if (error != 0) return total != 0 ? total : error;

                total += (int)count;
                localOffset += count;
                remoteOffset += count;
            }
            return total;
        }
        finally
        {
            buffer.Dispose();
        }
    }
}
