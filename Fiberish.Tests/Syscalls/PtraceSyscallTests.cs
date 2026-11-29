using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Native;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class PtraceSyscallTests
{
    private const ulong Buffer = 0x11000;
    private const ulong Code = 0x14000;
    private const uint Wnohang = 1;
    private const uint Wnowait = 0x01000000;
    private const uint Wall = 0x40000000;

    public static IEnumerable<object[]> GuestArchitectures()
    {
#if FIBER_GUEST_I386
        yield return [GuestArchitecture.I386];
#endif
#if FIBER_GUEST_AARCH64
        yield return [GuestArchitecture.AArch64];
#endif
    }

    [Theory]
    [MemberData(nameof(GuestArchitectures))]
    public void SeizeInterruptAndDetachReportOnlyToTheTracer(GuestArchitecture architecture)
    {
        using var env = CreateEnvironment(architecture);
        var parent = Fork(env.Task);
        var target = Fork(parent);
        InstallCode(target, target.CPU.IsAArch64 ? [0x1f, 0x20, 0x03, 0xd5] : [0x90]);

        Assert.Equal(0, Ptrace(env.Task, 0x4206, target.TID)); // SEIZE
        Assert.Equal(-(long)Errno.ESRCH, Ptrace(env.Task, 0x4204, target.TID, 1, Buffer));
        Assert.Equal(0, Wait(env.Task, target.TID, Wnohang));
        Assert.Equal(0, Ptrace(env.Task, 0x4207, target.TID)); // INTERRUPT
        RunSlice(target);

        Assert.Equal(0, Wait(parent, target.TID, Wnohang));
        Assert.Equal(-(long)Errno.ESRCH, Ptrace(parent, 7, target.TID));
        Assert.Equal(-(long)Errno.EFAULT, Wait(env.Task, target.TID, Wnohang, status: 0x9000));
        Assert.Equal(0, Invoke(env.Task, env.Engine.IsAArch64 ? 95u : 284u, 1, (uint)target.TID,
            Buffer + 16, 2 | Wnowait | Wall, 0)); // waitid(P_PID, ..., WSTOPPED | WNOWAIT)
        var sigchld = env.Engine.IsAArch64 ? Buffer + 32 : Buffer + 28;
        Assert.Equal(4u, ReadUInt32(env.Engine, Buffer + 24)); // CLD_TRAPPED
        Assert.Equal((uint)target.TID, ReadUInt32(env.Engine, sigchld));
        Assert.Equal(target.TID, Wait(env.Task, target.TID, Wnowait | Wall));
        Assert.Equal(0x80057fu, ReadUInt32(env.Engine, Buffer));
        Assert.Equal(target.TID, Wait(env.Task, target.TID, Wall));
        Assert.Equal(0, Wait(env.Task, target.TID, Wnohang));

        Assert.Equal(0, Ptrace(env.Task, 17, target.TID)); // DETACH
        Assert.Equal(-(long)Errno.ECHILD, Wait(env.Task, target.TID, Wnohang));
        RunSlice(target);
        Assert.Equal(Code + (target.CPU.IsAArch64 ? 4UL : 1UL), target.CPU.InstructionPointer);
    }

    [Theory]
    [MemberData(nameof(GuestArchitectures))]
    public void SyscallEntryCanChangeArgumentsAndReportsItsActualExitValue(GuestArchitecture architecture)
    {
        using var env = CreateEnvironment(architecture);
        var child = Fork(env.Task);
        var arm = child.CPU.IsAArch64;
        InstallCode(child, arm ? [1, 0, 0, 0xd4] : [0xcd, 0x80]);
        Assert.Equal(0, Ptrace(child, 0, 0)); // TRACEME
        SetSyscall(child.CPU, arm ? 172u : 20u, [0x11223344]);
        child.PostSignal((int)Signal.SIGSTOP);
        RunSlice(child);
        Assert.Equal(child.TID, Wait(env.Task, child.TID, Wall));
        Assert.Equal(0, Ptrace(env.Task, 0x4200, child.TID, data: 1)); // SETOPTIONS / TRACESYSGOOD
        Assert.Equal(0, Ptrace(env.Task, 24, child.TID)); // SYSCALL
        RunSlice(child);
        Assert.Equal(child.TID, Wait(env.Task, child.TID, Wall));
        Assert.Equal(0x857fu, ReadUInt32(env.Engine, Buffer));

        Assert.Equal(80, Ptrace(env.Task, 0x420e, child.TID, 80, Buffer));
        var entry = Read(env.Engine, Buffer, 80);
        Assert.Equal(1, entry[0]);
        Assert.Equal(arm ? 0xc00000b7u : 0x40000003u, BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(4)));
        Assert.Equal(arm ? 172UL : 20UL, BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(24)));
        Assert.Equal(0x11223344UL, BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(32)));

        // Change the pending call from getpid to close(fd) and supply an invalid fd.
        var regs = GetRegisterSet(env.Task, child, 1, arm ? 272 : 68);
        if (arm)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(regs, uint.MaxValue);
            Assert.Equal(0, SetRegisterSet(env.Task, child, 0x404, [57, 0, 0, 0]));
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(regs, uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(regs.AsSpan(44), 6);
        }
        Assert.Equal(0, SetRegisterSet(env.Task, child, 1, regs));

        Assert.Equal(0, Ptrace(env.Task, 24, child.TID));
        RunSlice(child);
        Assert.Equal(child.TID, Wait(env.Task, child.TID, Wall));
        Assert.Equal(0x857fu, ReadUInt32(env.Engine, Buffer));
        Assert.Equal(33, Ptrace(env.Task, 0x420e, child.TID, 33, Buffer));
        var exit = Read(env.Engine, Buffer, 33);
        Assert.Equal(2, exit[0]);
        Assert.Equal(-(long)Errno.EBADF, BinaryPrimitives.ReadInt64LittleEndian(exit.AsSpan(24)));
        Assert.Equal(1, exit[32]);

        Array.Resize(ref exit, 88);
        BinaryPrimitives.WriteInt64LittleEndian(exit.AsSpan(24), 42);
        exit[32] = 0;
        Assert.True(env.Engine.CopyToUser(Buffer, exit));
        Assert.Equal(0, Ptrace(env.Task, 0x4212, child.TID, 88, Buffer)); // SET_SYSCALL_INFO
        Assert.Equal(42UL, child.CPU.ReturnValue);
    }

    [Theory]
    [MemberData(nameof(GuestArchitectures))]
    public void PokeTextCopiesOnWriteInvalidatesDecodedCodeAndSupportsSingleStep(GuestArchitecture architecture)
    {
        using var env = CreateEnvironment(architecture);
        var arm = env.Engine.IsAArch64;
        var textAddress = arm ? 0x40_0000_0000UL : Code;
        if (arm)
            Assert.Equal(textAddress, ProcessAddressSpaceSync.Mmap(env.Mem, env.Engine, textAddress,
                LinuxConstants.PageSize, Protection.Read | Protection.Write,
                MapFlags.Private | MapFlags.Fixed | MapFlags.Anonymous, null, 0, "[debug text]"));
        var original = arm ? new byte[] { 0x20, 0, 0x80, 0xd2, 0x1f, 0x20, 0x03, 0xd5, 0, 0, 0, 0x14 }
            : [0x6a, 1, 0x58, 0x90, 0xeb, 0xfe]; // mov x0,#1; nop / push $1; pop eax; nop
        InstallCode(env.Task, original, textAddress);
        var child = Fork(env.Task);
        child.CPU.StackPointer = Code - 16;
        RunSlice(child, arm ? 1 : 2);
        Assert.Equal(1UL, child.CPU.ReturnValue);

        child.CPU.InstructionPointer = textAddress;
        Assert.Equal(0, Ptrace(env.Task, 16, child.TID)); // ATTACH
        RunSlice(child);
        Assert.Equal(child.TID, Wait(env.Task, child.TID, Wall));
        Assert.Equal(0x137fu, ReadUInt32(env.Engine, Buffer));

        var patched = arm ? 0xd503201fd2800540UL : 0x90582a6aUL;
        Assert.Equal(0, Ptrace(env.Task, 4, child.TID, textAddress, patched));
        Assert.Equal(0, Ptrace(env.Task, 1, child.TID, textAddress, Buffer));
        Assert.Equal(patched, arm ? BinaryPrimitives.ReadUInt64LittleEndian(Read(env.Engine, Buffer, 8))
            : ReadUInt32(env.Engine, Buffer));
        Assert.Equal(original, Read(env.Engine, textAddress, original.Length));
        Assert.Equal(IntPtr.Zero, child.CPU.GetPhysicalAddressSafe(textAddress, isWrite: true));

        Assert.Equal(0, Ptrace(env.Task, 9, child.TID)); // SINGLESTEP
        RunSlice(child);
        Assert.Equal(child.TID, Wait(env.Task, child.TID, Wall));
        Assert.Equal(0x57fu, ReadUInt32(env.Engine, Buffer));
        Assert.Equal(textAddress + (arm ? 4UL : 2UL), child.CPU.InstructionPointer);
        if (!arm)
        {
            Assert.Equal(0, Ptrace(env.Task, 9, child.TID));
            RunSlice(child);
            Assert.Equal(child.TID, Wait(env.Task, child.TID, Wall));
        }
        Assert.Equal(42UL, child.CPU.ReturnValue);
    }

    [Theory]
    [MemberData(nameof(GuestArchitectures))]
    public void NonParentTracerConsumesExitBeforeRealParentAndExitKillWakesStoppedTracees(
        GuestArchitecture architecture)
    {
        using var env = CreateEnvironment(architecture);
        var parent = Fork(env.Task);
        var target = Fork(parent);
        var arm = target.CPU.IsAArch64;
        InstallCode(target, arm ? [1, 0, 0, 0xd4] : [0xcd, 0x80]);
        SetSyscall(target.CPU, arm ? 94u : 252u, [23]);
        Assert.Equal(0, Ptrace(env.Task, 16, target.TID));
        RunSlice(target);
        Assert.Equal(target.TID, Wait(env.Task, target.TID, Wall));
        Assert.Equal(0, Ptrace(env.Task, 0x4200, target.TID, data: 0x40)); // TRACEEXIT
        Assert.Equal(0, Ptrace(env.Task, 7, target.TID));
        RunSlice(target);
        Assert.Equal(target.TID, Wait(env.Task, target.TID, Wall));
        Assert.Equal(0x6057fu, ReadUInt32(env.Engine, Buffer));
        Assert.Equal(0, Ptrace(env.Task, 0x4201, target.TID, data: Buffer));
        Assert.Equal(23u << 8, ReadUInt32(env.Engine, Buffer));
        Assert.Equal(0, Ptrace(env.Task, 7, target.TID));
        RunSlice(target);

        Assert.Equal(0, Wait(parent, target.TID, Wnohang));
        Assert.Equal(target.TID, Wait(env.Task, target.TID, Wall));
        Assert.Equal(23u << 8, ReadUInt32(env.Engine, Buffer));
        Assert.Equal(target.TID, Wait(parent, target.TID, Wall));
        Assert.Equal(23u << 8, ReadUInt32(parent.CPU, Buffer));
        Assert.Equal(-(long)Errno.ECHILD, Wait(parent, target.TID, Wnohang));

        var tracer = Fork(env.Task);
        target = Fork(parent);
        Assert.Equal(0, Ptrace(tracer, 0x4206, target.TID, data: 0x100000)); // SEIZE / EXITKILL
        Assert.Equal(0, Ptrace(tracer, 0x4207, target.TID));
        RunSlice(target);
        Invoke(tracer, arm ? 94u : 252u, 0);
        RunSlice(target);
        Assert.Equal(target.TID, Wait(parent, target.TID, Wall));
        Assert.Equal((uint)Signal.SIGKILL, ReadUInt32(parent.CPU, Buffer));
    }

    [Theory]
    [MemberData(nameof(GuestArchitectures))]
    public void AttachRequiresMatchingCredentialsAndDumpability(GuestArchitecture architecture)
    {
        using var env = CreateEnvironment(architecture);
        var child = Fork(env.Task);
        var tracer = env.Process;
        tracer.UID = tracer.EUID = tracer.SUID = 1000;
        tracer.GID = tracer.EGID = tracer.SGID = 1000;
        Assert.Equal(-(long)Errno.EPERM, Ptrace(env.Task, 16, child.TID));

        child.Process.UID = child.Process.EUID = child.Process.SUID = tracer.UID;
        child.Process.GID = child.Process.EGID = child.Process.SGID = tracer.GID;
        child.Process.Dumpable = 0;
        Assert.Equal(-(long)Errno.EPERM, Ptrace(env.Task, 16, child.TID));
        Assert.Equal(-(long)Errno.ECHILD, Wait(env.Task, child.TID + 100, Wnohang));

        child.Process.Dumpable = 1;
        Assert.Equal(0, Ptrace(env.Task, 16, child.TID));
        RunSlice(child);
        Assert.Equal(child.TID, Wait(env.Task, child.TID, Wall));
    }

    private static SyscallTestEnv CreateEnvironment(GuestArchitecture architecture)
    {
        var env = new SyscallTestEnv(architecture: architecture);
        env.Scheduler.RegisterProcess(env.Process);
        return env;
    }

    private static FiberTask Fork(FiberTask parent) =>
        parent.Clone((int)Signal.SIGCHLD, 0, 0, 0, 0).GetAwaiter().GetResult();

    private static void InstallCode(FiberTask task, byte[] bytes, ulong address = Code)
    {
        Assert.True(task.Process.Mem.PrefaultRange(address, LinuxConstants.PageSize, task.CPU, true));
        Assert.True(task.CPU.CopyToUser(address, bytes));
        Assert.Equal(0, ProcessAddressSpaceSync.Mprotect(task.Process.Mem, task.CPU, address,
            LinuxConstants.PageSize, Protection.Read | Protection.Exec));
        task.CPU.InstructionPointer = address;
    }

    private static void RunSlice(FiberTask task, int instructions = 1)
    {
        task.Status = FiberTaskStatus.Running;
        task.RunSlice(instructions);
    }

    private static long Ptrace(FiberTask caller, uint request, int pid, ulong address = 0, ulong data = 0) =>
        Invoke(caller, caller.CPU.IsAArch64 ? 117u : 26u, request, (uint)pid, address, data);

    private static long Wait(FiberTask waiter, int pid, uint options, ulong status = Buffer) =>
        Invoke(waiter, waiter.CPU.IsAArch64 ? 260u : 114u, (uint)pid, status, options, 0);

    private static long Invoke(FiberTask task, uint number, params ulong[] args)
    {
        SetSyscall(task.CPU, number, args);
        Assert.True(task.Process.Syscalls.Handle(task.CPU, 0x80));
        return task.CPU.IsAArch64 ? (long)task.CPU.ReturnValue : (int)task.CPU.ReturnValue;
    }

    private static void SetSyscall(Engine cpu, uint number, ulong[] args)
    {
        if (cpu.IsAArch64)
        {
            cpu.WriteArmRegister(8, number);
            for (var i = 0; i < 6; i++) cpu.WriteArmRegister(i, i < args.Length ? args[i] : 0);
        }
        else
        {
            cpu.RegWrite(Reg.EAX, number);
            Reg[] registers = [Reg.EBX, Reg.ECX, Reg.EDX, Reg.ESI, Reg.EDI, Reg.EBP];
            for (var i = 0; i < 6; i++) cpu.RegWrite(registers[i], i < args.Length ? (uint)args[i] : 0);
        }
    }

    private static byte[] Read(Engine engine, ulong address, int len)
    {
        var result = new byte[len];
        Assert.True(engine.CopyFromUser(address, result));
        return result;
    }

    private static uint ReadUInt32(Engine engine, ulong address) =>
        BinaryPrimitives.ReadUInt32LittleEndian(Read(engine, address, 4));

    private static byte[] GetRegisterSet(FiberTask tracer, FiberTask target, uint note, int size)
    {
        WriteIovec(tracer.CPU, size);
        Assert.Equal(0, Ptrace(tracer, 0x4204, target.TID, note, Buffer));
        return Read(tracer.CPU, Buffer + 16, size);
    }

    private static long SetRegisterSet(FiberTask tracer, FiberTask target, uint note, byte[] registers)
    {
        WriteIovec(tracer.CPU, registers.Length);
        Assert.True(tracer.CPU.CopyToUser(Buffer + 16, registers));
        return Ptrace(tracer, 0x4205, target.TID, note, Buffer);
    }

    private static void WriteIovec(Engine engine, int size)
    {
        Span<byte> iov = stackalloc byte[16];
        if (engine.IsAArch64)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(iov, Buffer + 16);
            BinaryPrimitives.WriteUInt64LittleEndian(iov[8..], (ulong)size);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(iov, (uint)(Buffer + 16));
            BinaryPrimitives.WriteUInt32LittleEndian(iov[4..], (uint)size);
        }
        Assert.True(engine.CopyToUser(Buffer, iov[..(engine.IsAArch64 ? 16 : 8)]));
    }
}
