using System.Text;
using Fiberish.Core;
using Microsoft.Extensions.Logging;

namespace Fiberish.VFS;

// Forward early guest init output to the emulator log before Android logd starts.
internal sealed class GuestKmsgInode : Inode, IFilePrivateSnapshot
{
    private readonly ILogger _logger;
    private readonly bool _debug;

    internal GuestKmsgInode(SuperBlock superBlock, ILogger logger, bool debug)
    {
        _logger = logger;
        _debug = debug;
        SuperBlock = superBlock;
        Type = InodeType.CharDev;
        Ino = debug ? 0x10cUL : 0x10bUL;
        Rdev = 0x10b; // mem major 1, kmsg minor 11
        Mode = debug ? 0x192 : 0x180; // 0622 or 0600
        SetInitialLinkCount(1, "Guest kmsg registration");
    }

    // This implementation is a host-log sink: it has no guest ring, cursor,
    // pending read, private data, or wait queue. File flags and position are
    // captured by the file graph; host log output is not guest state.
    public string SnapshotKind => _debug ? "podish.kmsg-debug.v1" : "podish.kmsg.v1";

    public byte[] CaptureFilePrivateSnapshot(LinuxFile file)
    {
        if (!ReferenceEquals(file.OpenedInode, this) || file.PrivateData != null)
            throw new NotSupportedException("Invalid guest kmsg open state.");
        return [1];
    }

    public void RestoreFilePrivateSnapshot(LinuxFile file, ReadOnlySpan<byte> record)
    {
        if (!ReferenceEquals(file.OpenedInode, this) || file.PrivateData != null || record.Length != 1 || record[0] != 1)
            throw new InvalidDataException("Invalid guest kmsg checkpoint.");
    }

    public override int WriteFromHost(FiberTask? task, LinuxFile file, ReadOnlySpan<byte> buffer, long offset)
    {
#if PODISH_BOOT_PROFILE
        if (!buffer.IsEmpty)
            _logger.LogWarning("[guest kmsg] {Message}", Encoding.UTF8.GetString(buffer).TrimEnd('\r', '\n'));
#else
        if (_logger.IsEnabled(LogLevel.Information) && !buffer.IsEmpty)
        {
            var message = Encoding.UTF8.GetString(buffer).TrimEnd('\r', '\n');
            _logger.LogInformationDeferred("[guest kmsg] {Message}", $"{message}");
        }
#endif
        return buffer.Length;
    }
}
