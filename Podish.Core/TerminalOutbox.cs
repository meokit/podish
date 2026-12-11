namespace Podish.Core;

/// <summary>
///     Holds a terminal packet that could not be written to the output ring.
/// </summary>
/// <remarks>
///     The ring is drained by the page, which may be blocked while the guest exits;
///     the managed retry window then expires. The packet is kept here and the worker
///     hands it to the page through <c>TakePendingTerminal</c> after the session
///     returns, so delivery no longer depends on ring capacity or a later scheduler
///     tick. A packet accepted by the ring is never also kept here.
/// </remarks>
public sealed class TerminalOutbox
{
    private byte[]? _pending;

    public bool HasPending
    {
        get
        {
            lock (this) return _pending != null;
        }
    }

    /// <summary>Drops any pending packet after one was delivered through the ring.</summary>
    public void MarkDelivered()
    {
        lock (this) _pending = null;
    }

    /// <summary>Keeps one packet for the explicit take path; a second replaces it.</summary>
    public void Stash(ReadOnlySpan<byte> payload)
    {
        lock (this) _pending = payload.ToArray();
    }

    /// <summary>Returns the pending packet once, then forgets it.</summary>
    public byte[]? TakePending()
    {
        lock (this)
        {
            var pending = _pending;
            _pending = null;
            return pending;
        }
    }
}
