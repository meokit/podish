using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.X86.Native;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    private const ulong NtPrstatus = 1;
    private const ulong NtFpregset = 2;
    private const ulong NtPrxfpreg = 0x46e62b7f;
    private const ulong NtArmTls = 0x401;
    private const ulong NtArmSystemCall = 0x404;

    // struct user_regs_struct, up to the segment selectors.
    private static readonly Reg[] I386PtraceGprs = [Reg.EBX, Reg.ECX, Reg.EDX, Reg.ESI, Reg.EDI, Reg.EBP, Reg.EAX];
    private static readonly uint[] I386SegmentSelectors = [0x2b, 0x2b, 0, 0x63];

    private static int PtraceRegSet(Engine tracer, FiberTask target, ulong note, ulong iovPtr, bool write)
    {
        var size = target.CPU.IsAArch64
            ? note switch { NtPrstatus => 272, NtFpregset => 528, NtArmTls => 16, NtArmSystemCall => 4, _ => 0 }
            : note switch { NtPrstatus => 68, NtFpregset => 108, NtPrxfpreg => 512, _ => 0 };
        if (size == 0) return -(int)Errno.EINVAL;
        var word = tracer.IsAArch64 ? 8 : 4;
        Span<byte> iov = stackalloc byte[2 * word];
        if (!tracer.CopyFromUser(iovPtr, iov)) return -(int)Errno.EFAULT;
        var address = ReadPtraceWord(iov[..word]);
        var length = ReadPtraceWord(iov[word..]);
        var align = target.CPU.IsAArch64 && note is NtPrstatus or NtArmTls ? 8u : 4u;
        if (length % align != 0) return -(int)Errno.EINVAL;
        var count = (int)Math.Min(length, (ulong)size);
        var ret = PtraceRegisterBuffer(tracer, target, note, address, size, write, count);
        return ret < 0 ? ret : PtraceWriteWord(tracer, iovPtr + (uint)word, (ulong)count);
    }

    private static int PtraceRegisterBuffer(Engine tracer, FiberTask target, ulong note, ulong address, int size,
        bool write, int count = -1)
    {
        if (count < 0) count = size;
        Span<byte> registers = stackalloc byte[size];
        registers.Clear();
        TransferPtraceRegisters(target, note, registers, write: false);
        if (!write) return tracer.CopyToUser(address, registers[..count]) ? 0 : -(int)Errno.EFAULT;
        if (!tracer.CopyFromUser(address, registers[..count])) return -(int)Errno.EFAULT;
        return TransferPtraceRegisters(target, note, registers, write: true);
    }

    private static int PtraceI386User(Engine tracer, FiberTask target, ulong address, ulong data, bool write)
    {
        if (address % 4 != 0 || address >= 284) return -(int)Errno.EIO;
        if (address < 68)
        {
            Span<byte> regs = stackalloc byte[68];
            TransferPtraceRegisters(target, NtPrstatus, regs, write: false);
            var word = regs.Slice((int)address, 4);
            if (!write) return PtraceWriteWord(tracer, data, ReadPtraceWord(word));
            WritePtraceWord(word, data);
            return TransferPtraceRegisters(target, NtPrstatus, regs, write: true);
        }

        // Linux i386 struct user ends with u_debugreg[8]. The emulator has no hardware watchpoints.
        if (!write) return PtraceWriteWord(tracer, data, 0);
        return address is >= 252 and not (268 or 272) && (data == 0 || address == 276)
            ? 0 : -(int)Errno.EIO;
    }

    private static int TransferPtraceRegisters(FiberTask target, ulong note, Span<byte> buffer, bool write)
    {
        var engine = target.CPU;
        if (engine.IsAArch64)
        {
            switch (note)
            {
                case NtPrstatus:
                    if (write && (ReadPtraceWord(buffer[264..]) & 0xf) != 0) return -(int)Errno.EINVAL;
                    for (var i = 0; i < 33; i++) TransferArmRegister(engine, i, buffer.Slice(i * 8, 8), write);
                    TransferArmRegister(engine, 34, buffer[264..], write);
                    break;
                case NtFpregset:
                    for (var i = 0; i < 64; i++) TransferArmRegister(engine, 64 + i, buffer.Slice(i * 8, 8), write);
                    TransferArmRegister(engine, 36, buffer.Slice(512, 4), write);
                    TransferArmRegister(engine, 35, buffer.Slice(516, 4), write);
                    break;
                case NtArmTls:
                    TransferArmRegister(engine, 33, buffer[..8], write);
                    break;
                case NtArmSystemCall:
                    if (write) target.PtraceSyscallNumber = (uint)ReadPtraceWord(buffer);
                    else WritePtraceWord(buffer, target.PtraceInSyscall ? target.PtraceSyscallNumber : uint.MaxValue);
                    break;
            }
            return 0;
        }

        if (note != NtPrstatus)
        {
            TransferI386FpRegisters(engine, buffer, write, note == NtPrxfpreg);
            return 0;
        }

        if (write)
        {
            for (var i = 0; i < I386PtraceGprs.Length; i++)
                engine.RegWrite(I386PtraceGprs[i], BinaryPrimitives.ReadUInt32LittleEndian(buffer[(4 * i)..]));
            target.PtraceSyscallNumber = BinaryPrimitives.ReadUInt32LittleEndian(buffer[44..]);
            engine.Eip = BinaryPrimitives.ReadUInt32LittleEndian(buffer[48..]);
            engine.Eflags = (engine.Eflags & ~0x40dd5u) |
                            (BinaryPrimitives.ReadUInt32LittleEndian(buffer[56..]) & 0x40dd5u);
            engine.RegWrite(Reg.ESP, BinaryPrimitives.ReadUInt32LittleEndian(buffer[60..]));
        }
        else
        {
            for (var i = 0; i < I386PtraceGprs.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(buffer[(4 * i)..], engine.RegRead(I386PtraceGprs[i]));
            for (var i = 0; i < I386SegmentSelectors.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(buffer[(28 + 4 * i)..], I386SegmentSelectors[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer[44..],
                target.PtraceInSyscall ? target.PtraceSyscallNumber : uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer[48..], engine.Eip);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer[52..], 0x23);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer[56..], engine.Eflags);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer[60..], engine.RegRead(Reg.ESP));
            BinaryPrimitives.WriteUInt32LittleEndian(buffer[64..], 0x2b);
        }
        return 0;
    }

    private static void TransferArmRegister(Engine engine, int reg, Span<byte> bytes, bool write)
    {
        if (write) engine.WriteArmRegister(reg, ReadPtraceWord(bytes));
        else WritePtraceWord(bytes, engine.ReadArmRegister(reg));
    }

    private static unsafe void TransferI386FpRegisters(Engine engine, Span<byte> bytes, bool write, bool fxsave)
    {
        var state = engine.State;
        var controlSize = fxsave ? 2 : 4;
        if (write)
        {
            X86Native.SetFCW(state, BinaryPrimitives.ReadUInt16LittleEndian(bytes));
            X86Native.SetFSW(state, BinaryPrimitives.ReadUInt16LittleEndian(bytes[controlSize..]));
            var tags = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(2 * controlSize)..]);
            X86Native.SetFTW(state, fxsave ? ExpandFxsaveTags(tags, bytes) : tags);
            if (fxsave) X86Native.SetMXCSR(state, BinaryPrimitives.ReadUInt32LittleEndian(bytes[24..]));
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, X86Native.GetFCW(state));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes[controlSize..], X86Native.GetFSW(state));
            var tags = X86Native.GetFTW(state);
            if (fxsave)
            {
                byte abridged = 0;
                for (var i = 0; i < 8; i++)
                    if (((tags >> (2 * i)) & 3) != 3) abridged |= (byte)(1 << i);
                bytes[4] = abridged;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes[24..], X86Native.GetMXCSR(state));
            }
            else
                BinaryPrimitives.WriteUInt16LittleEndian(bytes[8..], tags);
        }

        var stOffset = fxsave ? 32 : 28;
        var stride = fxsave ? 16 : 10;
        for (var i = 0; i < 8; i++)
        {
            fixed (byte* st = bytes.Slice(stOffset + i * stride, 10))
            {
                if (write) X86Native.WriteFPUReg(state, i, st);
                else X86Native.ReadFPUReg(state, i, st);
            }
            if (!fxsave) continue;
            fixed (byte* xmm = bytes.Slice(160 + i * 16, 16))
            {
                if (write) X86Native.WriteXMM(state, i, xmm);
                else X86Native.ReadXMM(state, i, xmm);
            }
        }
    }

    private static ushort ExpandFxsaveTags(ushort abridged, ReadOnlySpan<byte> bytes)
    {
        var top = (BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]) >> 11) & 7;
        ushort full = 0;
        for (var i = 0; i < 8; i++)
        {
            var st = bytes[(32 + 16 * ((i - top) & 7))..];
            var exponent = BinaryPrimitives.ReadUInt16LittleEndian(st[8..]) & 0x7fff;
            var significand = BinaryPrimitives.ReadUInt64LittleEndian(st);
            int tag = (abridged & (1 << i)) == 0 ? 3
                : exponent == 0 && significand == 0 ? 1
                : exponent is 0 or 0x7fff || (significand >> 63) == 0 ? 2 : 0;
            full |= (ushort)(tag << (2 * i));
        }
        return full;
    }
}
