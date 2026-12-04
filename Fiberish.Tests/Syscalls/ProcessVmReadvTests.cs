#if FIBER_GUEST_AARCH64
using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public sealed class ProcessVmReadvTests
{
    private const ulong Local = 0x10000, Remote = 0x10100;

    [Fact]
    public void SelfCopySplitsAndCoalescesIovecsAtFullWidthAddresses()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        var cpu = env.Engine;
        const ulong source = 0x40_0001_0000;
        Assert.Equal(source, ProcessAddressSpaceSync.Mmap(env.Mem, cpu, source, LinuxConstants.PageSize,
            Protection.Read | Protection.Write, MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous,
            null, 0, "process_vm_readv source"));
        Assert.True(env.Mem.PrefaultRange(source, LinuxConstants.PageSize, cpu, true));
        Assert.True(cpu.CopyToUser(source, "abcd"u8));
        Assert.True(cpu.CopyToUser(source + 32, "efghi"u8));

        SetVectors(cpu, Local, (0x11000, 3), (0x11020, 0), (0x11040, 6));
        SetVectors(cpu, Remote, (source, 4), (source + 32, 5));
        Assert.Equal(9, Invoke(env.Task, env.Task.TID, 3, 2));
        Assert.Equal("abc"u8.ToArray(), Read(cpu, 0x11000, 3));
        Assert.Equal("defghi"u8.ToArray(), Read(cpu, 0x11040, 6));
    }

    [Fact]
    public void FaultsReturnTheBytesCopiedBeforeAnInaccessiblePage()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        var cpu = env.Engine;
        const ulong last = 0x14fff; // SyscallTestEnv maps through page 0x14000.
        Assert.True(cpu.CopyToUser(last, [0x42]));
        Assert.True(cpu.CopyToUser(0x11000, [0x99, 0xaa]));

        SetVectors(cpu, Local, (0x11000, 2));
        SetVectors(cpu, Remote, (last, 2));
        Assert.Equal(1, Invoke(env.Task, env.Process.TGID, 1, 1));
        Assert.Equal(new byte[] { 0x42, 0xaa }, Read(cpu, 0x11000, 2));

        SetVectors(cpu, Local, (last, 2));
        SetVectors(cpu, Remote, (0x11000, 2));
        Assert.Equal(1, Invoke(env.Task, env.Process.TGID, 1, 1));

        SetVectors(cpu, Local, (0x11000, 2));
        SetVectors(cpu, Remote, (last, 1), (ulong.MaxValue, 1));
        Assert.Equal(1, Invoke(env.Task, env.Process.TGID, 1, 2));
        SetVectors(cpu, Remote, (last + 1, 1));
        Assert.Equal(-(long)Errno.EFAULT, Invoke(env.Task, env.Process.TGID, 1, 1));
    }

    [Fact]
    public async Task RejectsInvalidArgumentsAndOtherProcessAddressSpaces()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        var pid = env.Process.TGID;
        Assert.Equal(-(long)Errno.EINVAL, Invoke(env.Task, pid, 1, 1, 1UL << 40));
        Assert.Equal(-(long)Errno.EINVAL, Invoke(env.Task, pid, ulong.MaxValue, 1));
        Assert.Equal(-(long)Errno.EINVAL, Invoke(env.Task, pid, 1, 1025));
        Assert.Equal(-(long)Errno.ESRCH, Invoke(env.Task, -1, 1, 1));
        Assert.Equal(0, Invoke(env.Task, pid, 0, 1));
        SetVectors(env.Engine, Local, (0, 0));
        SetVectors(env.Engine, Remote, (0, ulong.MaxValue));
        Assert.Equal(0, Invoke(env.Task, pid, 1, 1));
        var child = await env.Task.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0);
        Assert.Equal(-(long)Errno.EPERM, Invoke(env.Task, child.Process.TGID, 1, 1));
    }

    private static void SetVectors(Engine cpu, ulong address, params (ulong Base, ulong Length)[] vectors)
    {
        var entries = new byte[vectors.Length * 16];
        for (var i = 0; i < vectors.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(i * 16), vectors[i].Base);
            BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(i * 16 + 8), vectors[i].Length);
        }
        Assert.True(cpu.CopyToUser(address, entries));
    }

    private static byte[] Read(Engine cpu, ulong address, int length)
    {
        var result = new byte[length];
        Assert.True(cpu.CopyFromUser(address, result));
        return result;
    }

    private static long Invoke(FiberTask task, int pid, ulong localCount, ulong remoteCount, ulong flags = 0)
    {
        var cpu = task.CPU;
        cpu.WriteArmRegister(8, 270);
        cpu.WriteArmRegister(0, (uint)pid);
        cpu.WriteArmRegister(1, Local);
        cpu.WriteArmRegister(2, localCount);
        cpu.WriteArmRegister(3, Remote);
        cpu.WriteArmRegister(4, remoteCount);
        cpu.WriteArmRegister(5, flags);
        Assert.True(task.Process.Syscalls.Handle(cpu, 0x80));
        return (long)cpu.ReturnValue;
    }
}
#endif
