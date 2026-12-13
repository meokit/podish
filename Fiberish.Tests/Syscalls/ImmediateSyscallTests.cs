using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public sealed class ImmediateSyscallTests
{
    public static IEnumerable<object[]> Modes()
    {
#if FIBER_GUEST_AARCH64
        yield return [GuestArchitecture.AArch64, false];
        yield return [GuestArchitecture.AArch64, true];
#endif
#if FIBER_GUEST_I386
        yield return [GuestArchitecture.I386, false];
        yield return [GuestArchitecture.I386, true];
#endif
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void IdentitiesAndIoctlPreserveGenericDispatchSemantics(GuestArchitecture architecture, bool immediate)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        env.Sm.ImmediateSyscallsEnabled = immediate;
        bool arm = architecture == GuestArchitecture.AArch64;
        uint pid = arm ? 172u : X86SyscallNumbers.getpid;
        uint ppid = arm ? 173u : X86SyscallNumbers.getppid;
        uint tid = arm ? 178u : X86SyscallNumbers.gettid;
        uint ioctl = arm ? 29u : X86SyscallNumbers.ioctl;

        // Trace-enabled calls have the same results and still traverse common completion.
        foreach (bool trace in new[] { false, true })
        {
            env.Sm.Strace = trace;
            Assert.Equal(env.Process.TGID, Invoke(env, pid));
            Assert.Equal(env.Process.PPID, Invoke(env, ppid));
            Assert.Equal(env.Task.TID, Invoke(env, tid));
            Assert.Equal(-(int)Errno.EBADF, Invoke(env, ioctl, int.MaxValue, LinuxConstants.FIONREAD, 0x11000));
        }
        env.Sm.Strace = false;

        // A real synchronous device ioctl, including a user copy and errno paths.
        Assert.Equal(0, Invoke(env, arm ? 59u : X86SyscallNumbers.pipe2, 0x10000, 0));
        Span<byte> pipe = stackalloc byte[8];
        Assert.True(env.Engine.CopyFromUser(0x10000, pipe));
        uint readFd = BinaryPrimitives.ReadUInt32LittleEndian(pipe);
        uint writeFd = BinaryPrimitives.ReadUInt32LittleEndian(pipe[4..]);
        Assert.True(env.Engine.CopyToUser(0x12000, "hello"u8));
        Assert.Equal(5, Invoke(env, arm ? 64u : X86SyscallNumbers.write, writeFd, 0x12000, 5));
        Assert.Equal(0, Invoke(env, ioctl, readFd, LinuxConstants.FIONREAD, 0x11000));
        Span<byte> available = stackalloc byte[4];
        Assert.True(env.Engine.CopyFromUser(0x11000, available));
        Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(available));
        Assert.Equal(-(int)Errno.EFAULT, Invoke(env, ioctl, readFd, LinuxConstants.FIONREAD, 0));
        Assert.Equal(-(int)Errno.ENOTTY, Invoke(env, ioctl, readFd, uint.MaxValue, 0));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DeviceDispatchInvokesOnceAndPreservesArgumentWidthAndErrors(GuestArchitecture architecture, bool immediate)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        env.Sm.ImmediateSyscallsEnabled = immediate;
        var inode = new CountingIoctlInode { SuperBlock = env.Sm.MemfdSuperBlock, Type = InodeType.File };
        var dentry = new Dentry(FsName.FromString("ioctl-test"), inode, null, inode.SuperBlock);
        var file = new LinuxFile(dentry, FileFlags.O_RDWR, env.Sm.AnonMount);
        int fd = env.Sm.AllocFD(file);
        bool arm = architecture == GuestArchitecture.AArch64;
        uint ioctl = arm ? 29u : X86SyscallNumbers.ioctl;
        ulong arg = arm ? 0xfedcba9876543210UL : 0xfedcba98UL;

        Assert.Equal(42, Invoke(env, ioctl, (uint)fd, 1, arg));
        Assert.Equal(1, inode.Calls);
        Assert.Equal(arg, inode.Argument);
        Assert.Equal(-(int)Errno.EPERM, Invoke(env, ioctl, (uint)fd, 2, arg));
        Assert.Equal(2, inode.Calls);
        Assert.Equal(0, Invoke(env, arm ? 57u : X86SyscallNumbers.close, (uint)fd));
        Assert.Equal(-(int)Errno.EBADF, Invoke(env, ioctl, (uint)fd, 1, arg));
        Assert.Equal(2, inode.Calls);
    }

    private sealed class CountingIoctlInode : Inode
    {
        public int Calls;
        public ulong Argument;
        public override int Ioctl(LinuxFile linuxFile, FiberTask task, uint request, ulong arg)
        {
            Calls++;
            Argument = arg;
            if (request == 2) throw new UnauthorizedAccessException();
            return 42;
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void SchedulingUsesLinuxRawAbi(GuestArchitecture architecture, bool immediate)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        env.Sm.ImmediateSyscallsEnabled = immediate;
        var arm = env.Engine.IsAArch64;
        const uint ptr = 0x10000;
        void Put(int n) => Assert.True(env.Engine.CopyToUser(ptr, BitConverter.GetBytes(n)));
        int Read(uint offset)
        {
            Span<byte> word = stackalloc byte[4];
            Assert.True(env.Engine.CopyFromUser(ptr + offset, word));
            return BinaryPrimitives.ReadInt32LittleEndian(word);
        }

        Assert.Equal(0, Invoke(env, arm ? 140u : 97u, 0, 0, 8));
        Assert.Equal(12, Invoke(env, arm ? 141u : 96u, 0, 100));
        if (!arm)
        {
            Assert.Equal(0, Invoke(env, 34, 100));
            Assert.Equal(1, Invoke(env, 96));
        }
        Assert.Equal(99, Invoke(env, arm ? 125u : 159u, 2));
        Assert.Equal(1, Invoke(env, arm ? 126u : 160u, 1));
        Assert.Equal(0, Invoke(env, arm ? 125u : 159u, 5));
        Assert.Equal(-(long)Errno.EINVAL, Invoke(env, arm ? 126u : 160u, 4));
        Put(0);
        Assert.Equal(-(long)Errno.EINVAL, Invoke(env, arm ? 119u : 156u, 0, 2, ptr));
        Put(12);
        Assert.Equal(0, Invoke(env, arm ? 119u : 156u, 0, 2, ptr));
        Assert.Equal(2, Invoke(env, arm ? 120u : 157u, 0));
        Put(27);
        Assert.Equal(0, Invoke(env, arm ? 118u : 154u, 0, ptr));
        Put(0);
        Assert.Equal(0, Invoke(env, arm ? 121u : 155u, 100, ptr));
        Assert.Equal(27, Read(0));
        Assert.Equal(0, Invoke(env, arm ? 127u : 161u, 0, ptr));
        Assert.Equal(FiberTask.RoundRobinNs, Read(arm ? 8u : 4u));
        if (!arm)
        {
            Assert.Equal(0, Invoke(env, 423, 0, ptr));
            Assert.Equal(0, Read(4));
            Assert.Equal(FiberTask.RoundRobinNs, Read(8));
        }
        Put(0);
        Assert.Equal(-(long)Errno.EINVAL, Invoke(env, arm ? 122u : 241u, 0, 4, ptr));
        Put(3);
        Assert.Equal(0, Invoke(env, arm ? 122u : 241u, 0, 4, ptr));
        Assert.Equal(arm ? 8 : 4, Invoke(env, arm ? 123u : 242u, 0, 8, ptr));
        Assert.Equal(1, Read(0));
        Assert.Equal(-(long)Errno.ESRCH, Invoke(env, arm ? 123u : 242u, 999, 8, ptr));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void SchedulingChecksLimitsAndAttrVersions(GuestArchitecture architecture, bool immediate)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        env.Sm.ImmediateSyscallsEnabled = immediate;
        var arm = env.Engine.IsAArch64;
        uint set = arm ? 274u : 351u, get = arm ? 275u : 352u;
        const uint ptr = 0x10000;
        var data = new byte[64];
        void Put(int offset, int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);
            Assert.True(env.Engine.CopyToUser(ptr, data));
        }
        env.Process.UID = env.Process.EUID = 1000;
        Assert.Equal(-(long)Errno.EACCES, Invoke(env, arm ? 140u : 97u, 0, 0, uint.MaxValue));
        Put(0, 47);
        Assert.Equal(-(long)Errno.E2BIG, Invoke(env, set, 0, ptr));
        Assert.True(env.Engine.CopyFromUser(ptr, data));
        Assert.Equal(56, data[0]);
        Put(0, 64);
        Put(56, 1);
        Assert.Equal(-(long)Errno.E2BIG, Invoke(env, set, 0, ptr));
        Put(56, 0);
        Put(4, 1);
        Put(20, 5);
        Assert.Equal(-(long)Errno.EPERM, Invoke(env, set, 0, ptr));
        env.Process.ResourceLimits[LinuxConstants.RLIMIT_RTPRIO] = new ResourceLimit(5, 5);
        Assert.Equal(0, Invoke(env, set, 0, ptr));
        Assert.Equal(-(long)Errno.EINVAL, Invoke(env, get, 0, ptr, 47));
        Assert.Equal(0, Invoke(env, get, 0, ptr, 48));
        Assert.True(env.Engine.CopyFromUser(ptr, data));
        Assert.Equal(48, data[0]);
        Assert.Equal(1, data[4]);
        Assert.Equal(5, data[20]);
        Assert.Equal(-(long)Errno.EFAULT, Invoke(env, get, 0, 0x30000, 56));
    }

    private static long Invoke(SyscallTestEnv env, uint number, params ulong[] args)
    {
        var engine = env.Engine;
        engine.InstructionPointer = 0x14004;
        if (engine.IsAArch64)
        {
            engine.WriteArmRegister(8, number);
            for (int i = 0; i < 6; i++) engine.WriteArmRegister(i, i < args.Length ? args[i] : 0);
        }
        else
        {
            engine.RegWrite(Reg.EAX, number);
            Reg[] argumentRegisters = [Reg.EBX, Reg.ECX, Reg.EDX, Reg.ESI, Reg.EDI, Reg.EBP];
            for (int i = 0; i < 6; i++) engine.RegWrite(argumentRegisters[i], i < args.Length ? checked((uint)args[i]) : 0);
        }
        Assert.True(env.Sm.Handle(engine, 0x80));
        return engine.IsAArch64 ? unchecked((long)engine.ReturnValue) : unchecked((int)engine.ReturnValue);
    }
}
