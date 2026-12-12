using Fiberish.Native;

namespace Fiberish.Core;

public sealed class CheckpointSignalInfo
{
    public int Signo { get; set; }
    public int Errno { get; set; }
    public int Code { get; set; }
    public int? QueueOwnerUid { get; set; }
    public bool PendingWithoutInfo { get; set; }
    public bool HasFdPayload { get; set; }
    public uint TrapNumber { get; set; }
    public uint TrapError { get; set; }
    public uint FaultCr2 { get; set; }
    public int Pid { get; set; }
    public uint Uid { get; set; }
    public int Status { get; set; }
    public long Utime { get; set; }
    public long Stime { get; set; }
    public ulong Value { get; set; }
    public uint Addr { get; set; }
    public ulong? ArmFaultAddress { get; set; }
    public bool HasAddr { get; set; }
    public int TimerId { get; set; }
    public int Overrun { get; set; }
    public long Band { get; set; }
    public int Fd { get; set; }

    internal static CheckpointSignalInfo Capture(SigInfo s) => new() { Signo = s.Signo, Errno = s.Errno, Code = s.Code,
        QueueOwnerUid = s.QueueOwnerUid, PendingWithoutInfo = s.PendingWithoutInfo, HasFdPayload = s.HasFdPayload,
        TrapNumber = s.TrapNumber, TrapError = s.TrapError, FaultCr2 = s.FaultCr2, Pid = s.Pid, Uid = s.Uid,
        Status = s.Status, Utime = s.Utime, Stime = s.Stime, Value = s.Value, Addr = s.Addr,
        ArmFaultAddress = s.ArmFaultAddress, HasAddr = s.HasAddr, TimerId = s.TimerId, Overrun = s.Overrun,
        Band = s.Band, Fd = s.Fd };

    internal SigInfo Restore() => new() { Signo = Signo, Errno = Errno, Code = Code, QueueOwnerUid = QueueOwnerUid,
        PendingWithoutInfo = PendingWithoutInfo, HasFdPayload = HasFdPayload, TrapNumber = TrapNumber, TrapError = TrapError,
        FaultCr2 = FaultCr2, Pid = Pid, Uid = Uid, Status = Status, Utime = Utime, Stime = Stime, Value = Value,
        Addr = Addr, ArmFaultAddress = ArmFaultAddress, HasAddr = HasAddr, TimerId = TimerId, Overrun = Overrun,
        Band = Band, Fd = Fd };

    internal static void Validate(IReadOnlyList<CheckpointSignalInfo>? queue, ulong mask)
    {
        if (queue == null || queue.Count > 65536 || queue.Any(s => s == null || s.Signo is < 1 or > 64 ||
            (mask & (1UL << (s.Signo - 1))) == 0))
            throw new InvalidDataException("Invalid pending signal queue.");
    }
}
