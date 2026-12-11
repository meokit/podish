namespace Podish.Core;

/// <summary>
///     Bounded retry for a terminal packet that must not be dropped.
/// </summary>
/// <remarks>
///     The Browser output ring can be full exactly when the guest exits. Queuing the
///     terminal packet for a later retry is not reliable there: the session has ended,
///     so "later" may never happen and the page would receive no terminal event. Retry
///     synchronously, draining whatever can be drained and waiting for the drain
///     interrupt, until the packet is accepted or a bounded deadline expires.
/// </remarks>
public static class TerminalDelivery
{
    /// <summary>
    ///     Calls <paramref name="attempt" /> until it succeeds or <paramref name="timeoutMs" /> elapses.
    /// </summary>
    /// <returns>True when one attempt succeeded; false when the deadline expired.</returns>
    public static bool Deliver(Func<bool> attempt, Action wait, Func<long> clock, int timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(wait);
        ArgumentNullException.ThrowIfNull(clock);
        if (timeoutMs < 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));

        var deadline = clock() + timeoutMs;
        while (true)
        {
            if (attempt()) return true;
            if (clock() >= deadline) return false;
            wait();
        }
    }
}
