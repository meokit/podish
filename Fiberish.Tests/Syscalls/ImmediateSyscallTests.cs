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
