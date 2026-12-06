using System.Diagnostics;

namespace Fiberish.VFS;

/// <summary>
/// Opt-in measurements of logical byte-store operations. These are counts and
/// timings at the volume adapter boundary, not device/media write accounting.
/// </summary>
public readonly record struct PersistentVolumeProfileSnapshot(
    long CommitAttempts,
    long CommitSuccesses,
    long CommitNanoseconds,
    long MetadataSerializeNanoseconds,
    long MetadataWriteBytes,
    long PayloadWriteBytes,
    long PayloadWrites,
    long HeaderWriteBytes,
    long ReadBytes,
    long ReadCalls,
    long ReadNanoseconds,
    long WriteCalls,
    long WriteNanoseconds,
    long FlushCalls,
    long FlushNanoseconds,
    long QuotaScans,
    long QuotaScanNanoseconds)
{
    public string ToReportLine() => FormattableString.Invariant(
        $"PODISH_VOLUME_PROFILE commit_attempts={CommitAttempts} commit_successes={CommitSuccesses} commit_ns={CommitNanoseconds} metadata_serialize_ns={MetadataSerializeNanoseconds} metadata_write_bytes={MetadataWriteBytes} payload_write_bytes={PayloadWriteBytes} payload_writes={PayloadWrites} header_write_bytes={HeaderWriteBytes} read_bytes={ReadBytes} read_calls={ReadCalls} read_ns={ReadNanoseconds} write_calls={WriteCalls} write_ns={WriteNanoseconds} flush_calls={FlushCalls} flush_ns={FlushNanoseconds} quota_scans={QuotaScans} quota_scan_ns={QuotaScanNanoseconds}");
}

internal sealed class PersistentVolumeProfile
{
    internal long CommitAttempts, CommitSuccesses, CommitNanoseconds;
    internal long MetadataSerializeNanoseconds, MetadataWriteBytes;
    internal long PayloadWriteBytes, PayloadWrites, HeaderWriteBytes;
    internal long ReadBytes, ReadCalls, ReadNanoseconds;
    internal long WriteCalls, WriteNanoseconds;
    internal long FlushCalls, FlushNanoseconds;
    internal long QuotaScans, QuotaScanNanoseconds;

    internal static long Timestamp() => Stopwatch.GetTimestamp();
    internal static long ElapsedNanoseconds(long start) => Stopwatch.GetElapsedTime(start).Ticks * 100;

    internal PersistentVolumeProfileSnapshot Snapshot() => new(
        CommitAttempts, CommitSuccesses, CommitNanoseconds,
        MetadataSerializeNanoseconds, MetadataWriteBytes, PayloadWriteBytes, PayloadWrites, HeaderWriteBytes,
        ReadBytes, ReadCalls, ReadNanoseconds, WriteCalls, WriteNanoseconds,
        FlushCalls, FlushNanoseconds, QuotaScans, QuotaScanNanoseconds);
}
