using System.Buffers.Binary;
using System.Text.Json;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.Tests.Syscalls;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Snapshots;

public sealed class ZombieCheckpointTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ResourceLessZombiePreservesWaitAndReapAccounting(bool signaled, bool core)
    {
        using var source = new SyscallTestEnv();
        source.Scheduler.RegisterProcess(source.Process);
        var task = await source.Task.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        var child = task.Process;
        Assert.Throws<NotSupportedException>(() => child.CaptureZombieCheckpoint());
        child.AccumulateExitedThreadCpuTime(new CpuTimeSnapshot(2_000_000, 3_000_000));
        child.AccumulateChildrenCpuTime(new CpuTimeSnapshot(4_000_000, 5_000_000));
        var status = signaled ? 139 : 42;
        SyscallManager.FinalizeProcessExit(task, status, signaled, signaled ? (int)Signal.SIGSEGV : 0, core);
        Assert.Equal(ProcessState.Zombie, child.State);
        Assert.Empty(child.Threads);
        var state = JsonSerializer.Deserialize<CheckpointZombieProcess>(JsonSerializer.Serialize(child.CaptureZombieCheckpoint()))!;
        var invalid = JsonSerializer.Deserialize<CheckpointZombieProcess>(JsonSerializer.Serialize(state))!;
        invalid.UserCpuNs = -1;
        Assert.Throws<InvalidDataException>(() => Process.RestoreZombieCheckpoint(invalid));

        using var target = new SyscallTestEnv();
        target.Scheduler.RegisterProcess(target.Process);
        var restored = Process.RestoreZombieCheckpoint(state);
        Assert.True(restored.IsCheckpointZombie);
        Assert.Null(restored.Mem);
        Assert.Null(restored.Syscalls);
        target.Scheduler.RegisterProcess(restored);
        target.Process.Children.Add(restored.TGID);
        Assert.Equal(child.GetSelfCpuTimeSnapshot(), restored.GetSelfCpuTimeSnapshot());
        Assert.Equal(child.GetChildrenCpuTimeSnapshot(), restored.GetChildrenCpuTimeSnapshot());
        Assert.Contains("State:\tZ", ProcFsManager.GenerateStatus(restored));
        Assert.Contains(") Z ", ProcFsManager.GenerateStat(restored));
        Assert.Equal("", ProcFsManager.GenerateMaps(restored));
        Assert.Equal("", ProcFsManager.GenerateSmaps(restored));
        Assert.Equal(0, ProcFsManager.ReadPagemap(restored, 0, new byte[8]));
        target.Sm.MountStandardProc();
        var fdDirectory = target.Sm.PathWalk($"/proc/{restored.TGID}/fd");
        Assert.True(fdDirectory.IsValid);
        var contextual = Assert.IsAssignableFrom<IContextualDirectoryInode>(fdDirectory.Dentry!.Inode);
        Assert.Null(contextual.Lookup(target.Task, "0"u8));
        Assert.Equal(2, contextual.GetEntries(target.Task).Count);
        var mounts = target.Sm.PathWalk($"/proc/{restored.TGID}/mounts");
        Assert.True(mounts.IsValid);
        using (var mountsFile = new LinuxFile(mounts, FileFlags.O_RDONLY))
            Assert.Throws<FileNotFoundException>(() => ((ITaskContextBoundInode)mountsFile.OpenedInode!).BindTaskContext(mountsFile, target.Task));

        // WNOWAIT reports the exit without consuming it; wait4 then reaps once.
        Assert.Equal(0, target.Invoke("SysWaitId", 1, (uint)restored.TGID, 0x10000, 4 | 0x01000000, 0, 0));
        var info = new byte[128]; Assert.True(target.Engine.CopyFromUser(0x10000, info));
        Assert.Equal((int)Signal.SIGCHLD, BinaryPrimitives.ReadInt32LittleEndian(info));
        Assert.Equal(signaled ? core ? 3 : 2 : 1, BinaryPrimitives.ReadInt32LittleEndian(info.AsSpan(8)));
        Assert.Equal(restored.TGID, BinaryPrimitives.ReadInt32LittleEndian(info.AsSpan(12)));
        Assert.Equal(signaled ? (int)Signal.SIGSEGV : 42, BinaryPrimitives.ReadInt32LittleEndian(info.AsSpan(20)));
        Assert.Same(restored, target.Scheduler.GetProcess(restored.TGID));
        Assert.Equal(restored.TGID, target.Invoke("SysWait4", (uint)restored.TGID, 0x10100, 0, 0x11000, 0, 0));
        var waitStatus = new byte[4]; Assert.True(target.Engine.CopyFromUser(0x10100, waitStatus));
        Assert.Equal(signaled ? (int)Signal.SIGSEGV | (core ? 0x80 : 0) : 42 << 8,
            BinaryPrimitives.ReadInt32LittleEndian(waitStatus));
        Assert.Equal(new CpuTimeSnapshot(6_000_000, 8_000_000), target.Process.GetChildrenCpuTimeSnapshot());
        Assert.Null(target.Scheduler.GetProcess(restored.TGID));
        Assert.Equal(-(int)Errno.ECHILD, target.Invoke("SysWait4", (uint)restored.TGID, 0, 1, 0, 0, 0));
    }
}
