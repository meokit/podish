namespace Podish.Core;

/// <summary>
///     Layout and semantics of the terminal Browser control packet.
/// </summary>
/// <remarks>
///     The terminal packet reports the guest exit code and the storage close result as
///     separate fields. The page may only claim "Persistent /data retained" when the close
///     actually succeeded; a failed flush or a timed-out close must not be presented as a
///     successful retention.
/// </remarks>
public static class PodishExitNotice
{
    /// <summary>No persistent volume was attached.</summary>
    public const byte NoVolume = 0;

    /// <summary>The volume flushed and closed successfully.</summary>
    public const byte Closed = 1;

    /// <summary>Flush/close/lease release failed or timed out.</summary>
    public const byte Failed = 2;

    public const int ExitCodeOffset = 1;
    public const int StorageStatusOffset = 5;
    public const int MessageOffset = 6;
    public const int MaxMessageBytes = 512;

    /// <summary>Builds the terminal control payload: type, exit code, status, message.</summary>
    public static byte[] Build(byte controlType, int exitCode, byte storageStatus, string message)
    {
        var text = System.Text.Encoding.UTF8.GetBytes(message ?? "");
        if (text.Length > MaxMessageBytes)
            text = text[..MaxMessageBytes];
        var payload = new byte[MessageOffset + text.Length];
        payload[0] = controlType;
        BitConverter.TryWriteBytes(payload.AsSpan(ExitCodeOffset, 4), exitCode);
        payload[StorageStatusOffset] = storageStatus;
        text.CopyTo(payload.AsSpan(MessageOffset));
        return payload;
    }

    /// <summary>Reads back the fields the page consumes.</summary>
    public static (int ExitCode, byte StorageStatus, string Message) Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < MessageOffset)
            throw new ArgumentException("Exit packet is shorter than its fixed header.", nameof(payload));
        var exitCode = BitConverter.ToInt32(payload.Slice(ExitCodeOffset, 4));
        var status = payload[StorageStatusOffset];
        var message = System.Text.Encoding.UTF8.GetString(payload[MessageOffset..]);
        return (exitCode, status, message);
    }

    /// <summary>
    ///     Releases the persistent volume and reports whether retention succeeded.
    /// </summary>
    /// <returns>
    ///     <see cref="NoVolume" /> when nothing was attached, <see cref="Closed" /> when
    ///     flush/close completed, otherwise <see cref="Failed" /> with the diagnostic text.
    /// </returns>
    public static (byte Status, string Message) CloseVolume(IDisposable? volume, Action<string>? log = null)
    {
        if (volume is null) return (NoVolume, "");
        try
        {
            volume.Dispose();
            return (Closed, "");
        }
        catch (Exception error)
        {
            log?.Invoke($"[data-volume] close failed: {error}");
            return (Failed, error.Message);
        }
    }
}
