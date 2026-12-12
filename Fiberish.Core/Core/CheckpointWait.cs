namespace Fiberish.Core;

public sealed class CheckpointFutexKey
{
    public string Kind { get; set; } = "";
    public int IdentityId { get; set; }
    public ulong PageValue { get; set; }
    public ushort OffsetWithinPage { get; set; }
}

public sealed class CheckpointWait
{
    public string Kind { get; set; } = "";
    public int FileDescriptor { get; set; }
    public ulong FileArgument { get; set; }
    public byte[]? FileData { get; set; }
    public bool FileTimed { get; set; }
    public bool PtraceInSyscall { get; set; }
    public uint PtraceSyscallNumber { get; set; }
    public ulong PtraceSyscallArg0 { get; set; }
    public CheckpointFutexKey? FutexKey { get; set; }
    public uint Bitset { get; set; }
    public int Ordinal { get; set; }
    public int ClockId { get; set; }
    public long RemainingNs { get; set; }
    public long? RealtimeDeadlineNs { get; set; }
    public long? MonotonicDeadlineNs { get; set; }
    public long? RealtimeCapturedNs { get; set; }
    public ulong RemainingPointer { get; set; }
    public bool Time64 { get; set; }
    public int InterruptedResult { get; set; }
}
