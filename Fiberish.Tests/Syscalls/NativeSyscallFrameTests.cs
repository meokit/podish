using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.VFS;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public sealed class NativeSyscallFrameTests
{
    private const ulong Code = 0x14000;

    public static IEnumerable<object[]> Architectures()
    {
#if FIBER_GUEST_AARCH64
        yield return [GuestArchitecture.AArch64];
#endif
#if FIBER_GUEST_I386
        yield return [GuestArchitecture.I386];
#endif
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public unsafe void NativeSnapshotAndResultValidFlagPreserveLegacyHooks(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        var engine = env.Engine;
        bool arm = engine.IsAArch64;
        PrepareInstruction(env);
        var observation = new Observation(engine);
        var handle = GCHandle.Alloc(observation);
        try
        {
            var userdata = GCHandle.ToIntPtr(handle);
            X86Native.SetSyscallFrameHook(engine.State, &FrameHook, userdata);
            ulong wide = arm ? 0xfedcba9876543210UL : 0xfedcba98UL;
            ulong[] args = [1, 2, wide, 4, 5, 6];
            observation.WriteResult = true;
            Assert.Equal(-17, InvokeGuest(env, 123, args));
            Assert.Equal(1, observation.FrameCalls);
            Assert.Equal(123u, observation.Number);
            Assert.Equal(Code + (arm ? 4UL : 2UL), observation.Pc);
            Assert.Equal(args, observation.Arguments);

            // Without the explicit result-valid bit, native must preserve any
            // register value written by the callback instead of frame.Result.
            observation.WriteResult = false;
            Assert.Equal(73, InvokeGuest(env, 124, args));
            Assert.Equal(2, observation.FrameCalls);

            // An external CPU-only consumer replacing its interrupt hook must
            // receive exactly one callback through the old ABI.
            X86Native.SetInterruptHook(engine.State, 0x80, &LegacyHook, userdata);
            Assert.Equal(91, InvokeGuest(env, 125, args));
            Assert.Equal(2, observation.FrameCalls);
            Assert.Equal(1, observation.LegacyCalls);
        }
        finally
        {
            X86Native.SetSyscallFrameHook(engine.State, null, 0);
            X86Native.SetInterruptHook(engine.State, 0x80, null, 0);
            handle.Free();
        }
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public void TaskOwnedHookAndCustomManagedHookRetainSemantics(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        PrepareInstruction(env);
        bool arm = env.Engine.IsAArch64;
        uint getpid = arm ? 172u : X86SyscallNumbers.getpid;
        uint ioctl = arm ? 29u : X86SyscallNumbers.ioctl;
        uint pipe2 = arm ? 59u : X86SyscallNumbers.pipe2;
        uint write = arm ? 64u : X86SyscallNumbers.write;

        Assert.Equal(0, InvokeGuest(env, pipe2, 0x10000, 0));
        Span<byte> fds = stackalloc byte[8];
        Assert.True(env.Engine.CopyFromUser(0x10000, fds));
        uint rfd = BinaryPrimitives.ReadUInt32LittleEndian(fds);
        uint wfd = BinaryPrimitives.ReadUInt32LittleEndian(fds[4..]);
        Assert.True(env.Engine.CopyToUser(0x12000, "abc"u8));
        Assert.Equal(3, InvokeGuest(env, write, wfd, 0x12000, 3));

        Span<byte> available = stackalloc byte[4];
        foreach (bool enabled in new[] { false, true })
        {
            env.Engine.SyscallFrameEnabled = enabled;
            Assert.Equal(env.Process.TGID, InvokeGuest(env, getpid));
            Assert.Equal(Code, env.Task.SyscallEip);
            Assert.Equal(0, InvokeGuest(env, ioctl, rfd, LinuxConstants.FIONREAD, 0x11000));
            Assert.True(env.Engine.CopyFromUser(0x11000, available));
            Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(available));
            Assert.Equal(-(int)Errno.EFAULT, InvokeGuest(env, ioctl, rfd, LinuxConstants.FIONREAD, 0));
            Assert.Equal(-(int)Errno.ENOSYS, InvokeGuest(env, 0xffff)); // non-whitelisted legacy path
        }

        var original = env.Engine.InterruptHandler;
        int calls = 0;
        env.Engine.InterruptHandler = (cpu, vector) =>
        {
            Assert.Same(env.Engine, cpu);
            Assert.Equal(0x80u, vector);
            calls++;
            cpu.SetSyscallResult(53);
            return true;
        };
        Assert.Equal(53, InvokeGuest(env, getpid));
        Assert.Equal(1, calls);
        env.Engine.InterruptHandler = original;
        Assert.Equal(env.Process.TGID, InvokeGuest(env, getpid));
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public unsafe void ManagerConsumesFrameOnlyOnEligibleNonTracingPath(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        bool arm = env.Engine.IsAArch64;
        uint getpid = arm ? 172u : X86SyscallNumbers.getpid;
        SetRegisters(env.Engine, 0xffff, []); // distinguish frame snapshot from live registers

        var frame = new X86Native.SyscallFrame { Number = getpid, PcAfter = Code + (arm ? 4UL : 2UL) };
        Assert.True(env.Sm.HandleSyscallFrame(env.Engine, &frame));
        Assert.Equal(X86Native.SyscallFrame.ResultValid, frame.Flags);
        Assert.Equal((ulong)env.Process.TGID, frame.Result);
        Assert.Equal(Code, env.Task.SyscallEip);
        // Frame result is committed by native, not by a managed register P/Invoke.
        Assert.Equal(arm ? 0UL : 0xffffUL, env.Engine.ReturnValue);

        env.Sm.Strace = true;
        frame.Flags = 0;
        Assert.True(env.Sm.HandleSyscallFrame(env.Engine, &frame));
        Assert.Equal(0u, frame.Flags);
        Assert.Equal(-(long)Errno.ENOSYS, SignedResult(env.Engine));
    }

#if FIBER_GUEST_AARCH64
    [Fact]
    public void PendingBinderIoctlReturnsWithoutCommittingFrameResult()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Sm.MountStandardDev();
        env.Sm.RegisterAndroidBinderDevices();
        PrepareInstruction(env);
        env.PutString(0x10000, "/dev/binder");

        long fd = InvokeGuest(env, 56, unchecked((ulong)-100L), 0x10000, 2); // blocking O_RDWR
        Assert.True(fd >= 0);
        // BINDER_WRITE_READ with no writes and an empty incoming command queue.
        Span<byte> exchange = stackalloc byte[48];
        exchange.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(exchange[24..], 256);
        BinaryPrimitives.WriteUInt64LittleEndian(exchange[40..], 0x12000);
        Assert.True(env.Engine.CopyToUser(0x11000, exchange));
        _ = InvokeGuest(env, 29, (ulong)fd, 0xc0306201, 0x11000);
        Assert.NotNull(env.Task.PendingSyscall);
        Assert.Equal(FiberTaskStatus.Waiting, env.Task.Status);
        // X0 must not be replaced by the frame's initial zero result.
        Assert.Equal((ulong)fd, env.Engine.ReturnValue);
    }
#endif

    private sealed class Observation(Engine engine)
    {
        public Engine Engine { get; } = engine;
        public bool WriteResult;
        public uint Number;
        public ulong Pc;
        public readonly ulong[] Arguments = new ulong[6];
        public int FrameCalls;
        public int LegacyCalls;
    }

    [UnmanagedCallersOnly]
    private static unsafe int FrameHook(nint state, X86Native.SyscallFrame* frame, nint userdata)
    {
        var observation = (Observation)GCHandle.FromIntPtr(userdata).Target!;
        observation.FrameCalls++;
        observation.Number = frame->Number;
        observation.Pc = frame->PcAfter;
        for (int i = 0; i < 6; i++) observation.Arguments[i] = frame->Arguments[i];
        frame->Result = unchecked((ulong)-17L);
        if (observation.WriteResult)
            frame->Flags |= X86Native.SyscallFrame.ResultValid;
        else
            observation.Engine.SetSyscallResult(73);
        return 1;
    }

    [UnmanagedCallersOnly]
    private static int LegacyHook(nint state, uint vector, nint userdata)
    {
        var observation = (Observation)GCHandle.FromIntPtr(userdata).Target!;
        observation.LegacyCalls++;
        observation.Engine.SetSyscallResult(91);
        return 1;
    }

    private static void PrepareInstruction(SyscallTestEnv env)
    {
        Assert.True(env.Engine.CopyToUser(Code, env.Engine.IsAArch64
            ? [0x01, 0x00, 0x00, 0xd4] : [0xcd, 0x80]));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(env.Mem, env.Engine, Code, LinuxConstants.PageSize,
            Protection.Read | Protection.Exec));
    }

    private static long InvokeGuest(SyscallTestEnv env, uint number, params ulong[] args)
    {
        SetRegisters(env.Engine, number, args);
        env.Engine.Step();
        return SignedResult(env.Engine);
    }

    private static long SignedResult(Engine engine) =>
        engine.IsAArch64 ? unchecked((long)engine.ReturnValue) : unchecked((int)engine.ReturnValue);

    private static void SetRegisters(Engine engine, uint number, ulong[] args)
    {
        engine.InstructionPointer = Code;
        if (engine.IsAArch64)
        {
            engine.WriteArmRegister(8, number);
            for (int i = 0; i < 6; i++) engine.WriteArmRegister(i, i < args.Length ? args[i] : 0);
        }
        else
        {
            engine.RegWrite(Reg.EAX, number);
            Reg[] registers = [Reg.EBX, Reg.ECX, Reg.EDX, Reg.ESI, Reg.EDI, Reg.EBP];
            for (int i = 0; i < 6; i++) engine.RegWrite(registers[i], i < args.Length ? checked((uint)args[i]) : 0);
        }
    }
}
