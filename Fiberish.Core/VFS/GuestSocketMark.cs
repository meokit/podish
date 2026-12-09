using System.Buffers.Binary;
using Fiberish.Core;
using Fiberish.Native;

namespace Fiberish.VFS;

/// <summary>
///     Guest-visible <c>SOL_SOCKET/SO_MARK</c> support.
///     <para>
///         The mark is stored per guest socket and never forwarded to a host OS socket: macOS and
///         unprivileged Linux reject <c>SO_MARK</c>, and Android's <c>fwmarkd</c> marks the client
///         fds it transfers over <c>SCM_RIGHTS</c> from a root/net_admin process.
///     </para>
/// </summary>
public static class GuestSocketMark
{
    /// <summary>Linux <c>SO_MARK</c>. Defined here to keep it out of the shared constants file.</summary>
    public const int SO_MARK = 36;

    public static int TrySet(FiberTask task, ReadOnlySpan<byte> value, ref uint mark)
    {
        // Linux checks the capability before the option length.
        if (!task.Process.HasEffectiveCapabilityOrRoot(Process.CapabilityNetAdmin))
            return -(int)Errno.EPERM;
        if (value.Length < 4) return -(int)Errno.EINVAL;

        mark = BinaryPrimitives.ReadUInt32LittleEndian(value[..4]);
        return 0;
    }

    public static int TryGet(Span<byte> destination, out int written, uint mark)
    {
        if (destination.Length < 4)
        {
            written = 0;
            return -(int)Errno.EINVAL;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination, mark);
        written = 4;
        return 0;
    }
}
