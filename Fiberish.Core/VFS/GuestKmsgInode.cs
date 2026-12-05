using System.Text;
using Fiberish.Core;
using Microsoft.Extensions.Logging;

namespace Fiberish.VFS;

// Forward early guest init output to the emulator log before Android logd starts.
internal sealed class GuestKmsgInode : Inode
{
    private readonly ILogger _logger;

    internal GuestKmsgInode(SuperBlock superBlock, ILogger logger, bool debug)
    {
        _logger = logger;
        SuperBlock = superBlock;
        Type = InodeType.CharDev;
        Ino = debug ? 0x10cUL : 0x10bUL;
        Rdev = 0x10b; // mem major 1, kmsg minor 11
        Mode = debug ? 0x192 : 0x180; // 0622 or 0600
        SetInitialLinkCount(1, "Guest kmsg registration");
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
