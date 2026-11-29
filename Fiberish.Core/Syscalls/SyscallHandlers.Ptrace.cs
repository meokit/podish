using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.X86.Native;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private enum PtraceRequest : ulong
    {
        Traceme = 0, PeekText, PeekData, PeekUser, PokeText, PokeData, PokeUser, Cont, Kill, SingleStep,
        GetRegs = 12, SetRegs, GetFpRegs, SetFpRegs, Attach, Detach, GetFpxRegs, SetFpxRegs,
        Syscall = 24, GetThreadArea,
        SetOptions = 0x4200, GetEventMsg, GetSigInfo, SetSigInfo, GetRegSet, SetRegSet,
        Seize, Interrupt, Listen, GetSigMask = 0x420a, SetSigMask,
        GetSyscallInfo = 0x420e, SetSyscallInfo = 0x4212
    }

    private const PtraceOptions SupportedPtraceOptions = PtraceOptions.Sysgood | PtraceOptions.Fork |
        PtraceOptions.Vfork | PtraceOptions.Clone | PtraceOptions.Exec | PtraceOptions.VforkDone |
        PtraceOptions.Exit | PtraceOptions.ExitKill;

    private int Ptrace(Engine engine, PtraceRequest request, int pid, ulong address, ulong data)
    {
        if (engine.Owner is not FiberTask caller) return -(int)Errno.ESRCH;

        if (request == PtraceRequest.Traceme)
        {
            if (caller.Ptrace != null) return -(int)Errno.EPERM;
            var parent = caller.CommonKernel.GetTask(caller.Process.PPID);
            if (parent == null)
                parent = caller.CommonKernel.GetProcess(caller.Process.PPID)?.Threads.FirstOrDefault();
            if (parent == null || !CanTrace(parent.Process, caller.Process)) return -(int)Errno.EPERM;
            PtraceState.Attach(parent, caller, false, 0);
            return 0;
        }

        var target = caller.CommonKernel.GetTask(pid);
        if (target == null || target.Exited || target.IsRetiring) return -(int)Errno.ESRCH;
        if (request is PtraceRequest.Attach or PtraceRequest.Seize)
        {
            var seized = request == PtraceRequest.Seize;
            if (seized && (address != 0 || (data & ~(ulong)SupportedPtraceOptions) != 0))
                return -(int)Errno.EIO;
            if (target.Process == caller.Process || target.Ptrace != null || !CanTrace(caller.Process, target.Process))
                return -(int)Errno.EPERM;
            PtraceState.Attach(caller, target, seized, seized ? (PtraceOptions)data : 0);
            if (!seized)
                target.PostSignalInfo(new SigInfo { Signo = (int)Signal.SIGSTOP, Pid = caller.PID, Uid = (uint)caller.Process.UID });
            return 0;
        }

        if (target.Ptrace is not { } trace || trace.Tracer != caller) return -(int)Errno.ESRCH;

        switch (request)
        {
            case PtraceRequest.Interrupt:
                if (!trace.Seized) return -(int)Errno.EIO;
                if (!trace.Stopped && !trace.InterruptPending)
                {
                    trace.InterruptPending = true;
                    if (trace.Listening) target.CommonKernel.Schedule(target);
                    else target.PostSignal((int)Signal.SIGSTOP);
                }
                return 0;
            case PtraceRequest.Kill:
                target.PostSignal((int)Signal.SIGKILL);
                return 0;
        }

        if (!trace.Stopped) return -(int)Errno.ESRCH;

        switch (request)
        {
            case PtraceRequest.Cont or PtraceRequest.Detach or PtraceRequest.SingleStep or PtraceRequest.Syscall:
                if (data > 64) return -(int)Errno.EIO;
                if (request == PtraceRequest.Detach) trace.Detach((int)data);
                else
                {
                    trace.SyscallTracing = request == PtraceRequest.Syscall;
                    trace.SingleStep = request == PtraceRequest.SingleStep;
                    trace.Resume((int)data);
                }
                return 0;
            case PtraceRequest.Listen:
                if (!trace.Seized || trace.Event != PtraceEvent.Stop) return -(int)Errno.EIO;
                trace.Resume(0);
                trace.Listening = true;
                return 0;
            case PtraceRequest.SetOptions:
                if ((data & ~(ulong)SupportedPtraceOptions) != 0) return -(int)Errno.EINVAL;
                trace.Options = (PtraceOptions)data;
                return 0;
            case PtraceRequest.PeekText or PtraceRequest.PeekData:
            case PtraceRequest.PokeText or PtraceRequest.PokeData:
                return PtraceMemory(engine, target, address, data,
                    request is PtraceRequest.PokeText or PtraceRequest.PokeData);
            case PtraceRequest.GetEventMsg:
                return PtraceWriteWord(engine, data, trace.Message);
            case PtraceRequest.GetSigInfo:
                return WriteSigInfo(engine, data, PtraceGetSigInfo(trace)) ? 0 : -(int)Errno.EFAULT;
            case PtraceRequest.SetSigInfo:
                return PtraceSetSigInfo(engine, trace, data);
            case PtraceRequest.GetSigMask:
            case PtraceRequest.SetSigMask:
                if (address != 8) return -(int)Errno.EINVAL;
                Span<byte> mask = stackalloc byte[8];
                if (request == PtraceRequest.GetSigMask)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(mask, target.SignalMask);
                    return engine.CopyToUser(data, mask) ? 0 : -(int)Errno.EFAULT;
                }
                if (!engine.CopyFromUser(data, mask)) return -(int)Errno.EFAULT;
                target.SignalMask = BinaryPrimitives.ReadUInt64LittleEndian(mask) & ~((1UL << 8) | (1UL << 18));
                return 0;
            case PtraceRequest.GetSyscallInfo:
                return PtraceGetSyscallInfo(engine, trace, address, data);
            case PtraceRequest.SetSyscallInfo:
                return PtraceSetSyscallInfo(engine, trace, address, data);
            case PtraceRequest.GetRegSet or PtraceRequest.SetRegSet:
                return PtraceRegSet(engine, target, address, data, request == PtraceRequest.SetRegSet);
            case PtraceRequest.PeekUser or PtraceRequest.PokeUser when !target.CPU.IsAArch64:
                return PtraceI386User(engine, target, address, data, request == PtraceRequest.PokeUser);
            case PtraceRequest.GetRegs or PtraceRequest.SetRegs when !target.CPU.IsAArch64:
                return PtraceRegisterBuffer(engine, target, NtPrstatus, data, 68, request == PtraceRequest.SetRegs);
            case PtraceRequest.GetFpRegs or PtraceRequest.SetFpRegs when !target.CPU.IsAArch64:
                return PtraceRegisterBuffer(engine, target, NtFpregset, data, 108, request == PtraceRequest.SetFpRegs);
            case PtraceRequest.GetFpxRegs or PtraceRequest.SetFpxRegs when !target.CPU.IsAArch64:
                return PtraceRegisterBuffer(engine, target, NtPrxfpreg, data, 512, request == PtraceRequest.SetFpxRegs);
            case PtraceRequest.GetThreadArea when !target.CPU.IsAArch64:
                return PtraceGetI386ThreadArea(engine, target.CPU, address, data);
            default:
                return -(int)Errno.EIO;
        }
    }

    internal static bool CanTrace(Process caller, Process target, bool filesystemCredentials = false)
    {
        const int capSysPtrace = 19;
        var uid = filesystemCredentials ? caller.FSUID : caller.UID;
        var gid = filesystemCredentials ? caller.FSGID : caller.GID;
        if (caller.HasEffectiveCapability(capSysPtrace) || uid == 0) return true;
        var caps = filesystemCredentials ? caller.CapEffective : caller.CapPermitted;
        return target.Dumpable == 1 &&
               uid == target.UID && uid == target.EUID && uid == target.SUID &&
               gid == target.GID && gid == target.EGID && gid == target.SGID &&
               (target.CapPermitted[0] & ~caps[0]) == 0 && (target.CapPermitted[1] & ~caps[1]) == 0;
    }

    private static int PtraceGetI386ThreadArea(Engine tracer, Engine target, ulong index, ulong data)
    {
        // set_thread_area and CLONE_SETTLS both use the emulator's single i386 TLS slot.
        if (index != 12) return -(int)Errno.EINVAL;
        Span<byte> descriptor = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor, (uint)index);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..], target.GetSegBase(Seg.GS));
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[8..], 0xfffff);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[12..], 0x51); // 32-bit, page limit, usable
        return tracer.CopyToUser(data, descriptor) ? 0 : -(int)Errno.EFAULT;
    }

    private static int PtraceMemory(Engine tracer, FiberTask tracee, ulong address, ulong data, bool write)
    {
        Span<byte> word = stackalloc byte[tracer.IsAArch64 ? 8 : 4];
        if (write) WritePtraceWord(word, data);
        if (!tracee.Process.Mem.AccessPtraceWord(tracee.CPU, address, word, write)) return -(int)Errno.EIO;
        return write || tracer.CopyToUser(data, word) ? 0 : -(int)Errno.EFAULT;
    }

    private static ulong ReadPtraceWord(ReadOnlySpan<byte> word) => word.Length == 4
        ? BinaryPrimitives.ReadUInt32LittleEndian(word)
        : BinaryPrimitives.ReadUInt64LittleEndian(word);

    private static void WritePtraceWord(Span<byte> word, ulong value)
    {
        if (word.Length == 4) BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)value);
        else BinaryPrimitives.WriteUInt64LittleEndian(word, value);
    }

    private static int PtraceWriteWord(Engine engine, ulong address, ulong value)
    {
        Span<byte> word = stackalloc byte[engine.IsAArch64 ? 8 : 4];
        WritePtraceWord(word, value);
        return engine.CopyToUser(address, word) ? 0 : -(int)Errno.EFAULT;
    }

    private static SigInfo PtraceGetSigInfo(PtraceState trace)
    {
        if (trace.StopKind == PtraceStop.Signal) return trace.SignalInfo;
        return new SigInfo
        {
            Signo = PtraceStopSignal(trace),
            Code = trace.Status >> 8,
            Pid = trace.Tracee.TID,
            Uid = (uint)trace.Tracee.Process.UID
        };
    }

    private static int PtraceStopSignal(PtraceState trace) => (trace.Status >> 8) & 0xff;

    private static int PtraceSetSigInfo(Engine engine, PtraceState trace, ulong data)
    {
        if (trace.StopKind != PtraceStop.Signal) return -(int)Errno.EINVAL;
        Span<byte> bytes = stackalloc byte[128];
        if (!engine.CopyFromUser(data, bytes)) return -(int)Errno.EFAULT;
        var info = trace.SignalInfo;
        var signo = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (signo < 1 || signo > 64) return -(int)Errno.EINVAL;
        info.Signo = signo;
        info.Errno = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
        info.Code = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]);
        var payload = bytes[(engine.IsAArch64 ? 16 : 12)..];
        if (info.HasAddr)
        {
            var addr = ReadPtraceWord(payload[..(engine.IsAArch64 ? 8 : 4)]);
            info.Addr = (uint)addr;
            info.ArmFaultAddress = engine.IsAArch64 ? addr : null;
        }
        else
        {
            info.Pid = BinaryPrimitives.ReadInt32LittleEndian(payload);
            info.Uid = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]);
            info.Value = ReadPtraceWord(payload.Slice(8, engine.IsAArch64 ? 8 : 4));
        }
        trace.SignalInfo = info;
        return 0;
    }

    private static int PtraceGetSyscallInfo(Engine engine, PtraceState trace, ulong size, ulong data)
    {
        Span<byte> info = stackalloc byte[80];
        info.Clear();
        var cpu = trace.Tracee.CPU;
        BinaryPrimitives.WriteUInt32LittleEndian(info[4..], cpu.IsAArch64 ? 0xc00000b7u : 0x40000003u);
        BinaryPrimitives.WriteUInt64LittleEndian(info[8..], cpu.InstructionPointer);
        BinaryPrimitives.WriteUInt64LittleEndian(info[16..], cpu.StackPointer);
        var len = 24;
        switch (PtraceSyscallInfoOp(trace))
        {
            case 1:
                info[0] = 1;
                Span<ulong> args = stackalloc ulong[6];
                cpu.ReadSyscall(args);
                BinaryPrimitives.WriteInt64LittleEndian(info[24..], (int)trace.Tracee.PtraceSyscallNumber);
                for (var i = 0; i < args.Length; i++)
                    BinaryPrimitives.WriteUInt64LittleEndian(info[(32 + i * 8)..], args[i]);
                len = 80;
                break;
            case 2:
                info[0] = 2;
                var result = cpu.IsAArch64 ? (long)cpu.ReturnValue : (int)cpu.ReturnValue;
                BinaryPrimitives.WriteInt64LittleEndian(info[24..], result);
                info[32] = result is < 0 and >= -4095 ? (byte)1 : (byte)0;
                len = 33;
                break;
        }
        return size == 0 || engine.CopyToUser(data, info[..(int)Math.Min(size, (ulong)len)]) ? len : -(int)Errno.EFAULT;
    }

    private static int PtraceSyscallInfoOp(PtraceState trace) => PtraceStopSignal(trace) != 0x85 ? 0
        : trace.StopKind switch { PtraceStop.SyscallEntry => 1, PtraceStop.SyscallExit => 2, _ => 0 };

    private static int PtraceSetSyscallInfo(Engine engine, PtraceState trace, ulong size, ulong data)
    {
        Span<byte> info = stackalloc byte[88]; // struct ptrace_syscall_info, including the largest union member
        if (size < (ulong)info.Length) return -(int)Errno.EINVAL;
        if (!engine.CopyFromUser(data, info)) return -(int)Errno.EFAULT;
        if (info[0] != PtraceSyscallInfoOp(trace) || info[0] == 0 ||
            info[1] != 0 || BinaryPrimitives.ReadUInt16LittleEndian(info[2..]) != 0)
            return -(int)Errno.EINVAL;

        var target = trace.Tracee;
        var cpu = target.CPU;
        var value = BinaryPrimitives.ReadInt64LittleEndian(info[24..]);
        if (info[0] == 2)
        {
            if (!cpu.IsAArch64 && value != (int)value) return -(int)Errno.ERANGE;
            cpu.SetSyscallResult(value);
            return 0;
        }

        if (value != (int)value) return -(int)Errno.ERANGE;
        Span<ulong> args = stackalloc ulong[6];
        for (var i = 0; i < args.Length; i++)
        {
            args[i] = BinaryPrimitives.ReadUInt64LittleEndian(info[(32 + i * 8)..]);
            if (!cpu.IsAArch64 && args[i] > uint.MaxValue) return -(int)Errno.ERANGE;
        }

        target.PtraceSyscallNumber = (uint)value;
        if (value == -1) return 0;
        for (var i = 0; i < args.Length; i++)
        {
            if (cpu.IsAArch64) cpu.WriteArmRegister(i, args[i]);
            else cpu.RegWrite(I386PtraceGprs[i], (uint)args[i]);
        }

        return 0;
    }
}
